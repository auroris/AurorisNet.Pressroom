using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pressroom.Contracts;

namespace Pressroom.Client;

/// <summary>Uses a caller-owned HttpClient, whose BaseAddress ends with a slash.</summary>
public sealed partial class PressroomClient(HttpClient httpClient) : IPdfRenderer
{
    // A newer server may add members to a response. Requests, and the server, stay strict.
    private static readonly JsonSerializerOptions ResponseOptions = new(JsonDefaults.Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip };

    public async Task<RenderedPdf> RenderAsync(RenderRequest request, CancellationToken cancellationToken = default)
    {
        await using var result = await RenderStreamAsync(request, cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        await result.PdfStream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        return new(buffer.ToArray(), result.FileName, result.PageCount, result.DurationMs);
    }

    public Task<PdfRenderResult> RenderAsync(string html, RenderOptions options, CancellationToken cancellationToken = default)
        => RenderStreamAsync(new RenderRequest { Html = html, Options = options }, cancellationToken);

    Task<PdfRenderResult> IPdfRenderer.RenderAsync(RenderRequest request, CancellationToken cancellationToken)
        => RenderStreamAsync(request, cancellationToken);

    /// <summary>
    /// Returns an owned response stream without buffering the PDF. The caller supplies cancellation
    /// while copying the stream and disposes the result. Retry and HTML fallback policy stay with the caller.
    /// </summary>
    public async Task<PdfRenderResult> RenderStreamAsync(RenderRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Printer is not null)
            throw new ArgumentException("Use PrintAsync for a request with a printer.", nameof(request));
        // The actual server may configure a maximum above the standard 60 seconds.
        var errors = RequestValidator.Validate(request, maxTimeoutMs: 300_000);
        if (errors.Count != 0)
            throw new ArgumentException("Invalid render request: " + string.Join("; ", errors.Select(x => $"{x.Key}: {string.Join(", ", x.Value)}")), nameof(request));

        using var message = new HttpRequestMessage(HttpMethod.Post, "v1/render")
        {
            Content = JsonContent.Create(request, options: JsonDefaults.Options)
        };
        message.Headers.Accept.ParseAdd("application/pdf");
        var response = await httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        try
        {
            if (!response.IsSuccessStatusCode)
                throw await ReadFailureAsync(response, cancellationToken).ConfigureAwait(false);
            if (response.Content.Headers.ContentType?.MediaType != "application/pdf")
                throw new HttpRequestException("Pressroom returned a successful response that is not a PDF.");
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var fileName = response.Content.Headers.ContentDisposition?.FileNameStar
                ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? request.FileName;
            var pages = ReadNumber(response, "X-Render-Pages");
            return new PdfRenderResult(stream, pages is >= 0 and <= int.MaxValue ? (int?)pages : null,
                RequestValidator.SanitizeFileName(fileName), ReadNumber(response, "X-Render-Duration-Ms"), response);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>Submits to a configured printer using the HttpClient's API key. Never retries automatically.</summary>
    public async Task<PrintJobResult> PrintAsync(RenderRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Printer is null)
            throw new ArgumentException("A configured printer identifier is required.", nameof(request));
        var errors = RequestValidator.Validate(request, maxTimeoutMs: 300_000);
        if (errors.Count != 0)
            throw new ArgumentException("Invalid print request: " + string.Join("; ", errors.Select(x => $"{x.Key}: {string.Join(", ", x.Value)}")), nameof(request));
        using var message = new HttpRequestMessage(HttpMethod.Post, "v1/render")
        {
            Content = JsonContent.Create(request, options: JsonDefaults.Options)
        };
        message.Headers.Accept.ParseAdd("application/json");
        using var response = await httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw await ReadFailureAsync(response, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Accepted || response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new HttpRequestException("Pressroom returned an unexpected print response.");
        var result = await ReadJsonAsync<PrintJobResult>(response.Content, cancellationToken).ConfigureAwait(false);
        if (result is null || string.IsNullOrWhiteSpace(result.JobId) || result.Status != "submitted"
            || !string.Equals(result.Printer, request.Printer, StringComparison.OrdinalIgnoreCase) || result.PageCount < 1)
            throw new HttpRequestException("Pressroom returned an invalid print receipt.");
        return result;
    }

    private static async Task<PressroomException> ReadFailureAsync(HttpResponseMessage response, CancellationToken cancellationToken,
        string fallbackTitle = "Pressroom rejected the render request.")
    {
        string? title = null, detail = null, code = null;
        bool? retryable = null;
        Dictionary<string, string[]>? validationErrors = null;
        if (response.Content.Headers.ContentType?.MediaType == "application/problem+json")
        {
            // Native IIS errors need not be JSON. Do not replace the status with a JSON parsing exception.
            try
            {
                using var problem = JsonDocument.Parse(await ReadBoundedContentAsync(response.Content, cancellationToken).ConfigureAwait(false));
                // Reading a member of anything but an object throws, which would also hide the status.
                if (problem.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (problem.RootElement.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String) title = t.GetString();
                    if (problem.RootElement.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String) detail = d.GetString();
                    if (problem.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString();
                    if (problem.RootElement.TryGetProperty("retryable", out var r) && r.ValueKind is JsonValueKind.True or JsonValueKind.False) retryable = r.GetBoolean();
                    if (problem.RootElement.TryGetProperty("errors", out var e) && e.ValueKind == JsonValueKind.Object)
                        validationErrors = e.Deserialize<Dictionary<string, string[]>>();
                }
            }
            catch (JsonException) { }
            catch (HttpRequestException) { }
        }
        var retryAfter = response.Headers.RetryAfter?.Delta;
        if (retryAfter is null && response.Headers.RetryAfter?.Date is { } date)
            retryAfter = TimeSpan.FromTicks(Math.Max(0, (date - DateTimeOffset.UtcNow).Ticks));
        return new PressroomException(response.StatusCode, title ?? fallbackTitle, detail, validationErrors, retryAfter) { Code = code, Retryable = retryable };
    }

    private const string HealthPath = "v1/health";
    private const string PrintersPath = "v1/printers";

    /// <summary>Checks readiness and, when requested, printer access without downloading response bodies.</summary>
    public async Task<HttpStatusCode> ProbeAsync(bool checkPrinters, CancellationToken cancellationToken = default)
    {
        using var health = await httpClient.GetAsync(HealthPath, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!health.IsSuccessStatusCode || !checkPrinters) return health.StatusCode;
        using var printers = await httpClient.GetAsync(PrintersPath, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        return printers.StatusCode;
    }

    /// <summary>Lists distinct printer identifiers from a response bounded to 1 MiB.</summary>
    public async Task<IReadOnlyList<string>> ListPrintersAsync(CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.GetAsync(PrintersPath, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw await ReadFailureAsync(response, cancellationToken, "Pressroom rejected the printer list request.").ConfigureAwait(false);
        var content = await ReadBoundedContentAsync(response.Content, cancellationToken).ConfigureAwait(false);
        try
        {
            using var json = JsonDocument.Parse(content);
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("printers", out var printers)
                || printers.ValueKind != JsonValueKind.Array)
                throw new JsonException("The response is not an object with a printers array.");
            var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in printers.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } name || !RequestValidator.IsPrinterIdentifier(name))
                    throw new JsonException("The response holds an invalid printer identifier.");
                names.Add(name);
            }
            return names.ToArray();
        }
        catch (JsonException exception) { throw new HttpRequestException("Pressroom returned an invalid printer list.", exception); }
    }

    /// <summary>
    /// True for a ready service and false for 503. Any other error status is not an answer about readiness
    /// (the health route needs no key, so a 401 or 404 comes from something else) and throws PressroomException.
    /// </summary>
    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.GetAsync(HealthPath, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable) return false;
        if (!response.IsSuccessStatusCode)
            throw await ReadFailureAsync(response, cancellationToken, "Pressroom did not answer the readiness check.").ConfigureAwait(false);
        return true;
    }

    /// <summary>Reads a successful JSON response. A body that is not the expected JSON is a failed response, not a parsing error.</summary>
    private static async Task<T?> ReadJsonAsync<T>(HttpContent content, CancellationToken cancellationToken)
    {
        var bytes = await ReadBoundedContentAsync(content, cancellationToken).ConfigureAwait(false);
        try { return JsonSerializer.Deserialize<T>(bytes, ResponseOptions); }
        catch (JsonException exception) { throw new HttpRequestException("Pressroom returned a response that is not the expected JSON.", exception); }
    }

    private static async Task<byte[]> ReadBoundedContentAsync(HttpContent content, CancellationToken cancellationToken)
    {
        const int limit = 1024 * 1024;
        if (content.Headers.ContentLength > limit) throw new HttpRequestException("Pressroom JSON response exceeds 1 MiB.");
        using var buffer = new MemoryStream();
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var chunk = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, limit + 1 - buffer.Length)), cancellationToken).ConfigureAwait(false)) != 0)
        {
            buffer.Write(chunk, 0, count);
            if (buffer.Length > limit) throw new HttpRequestException("Pressroom JSON response exceeds 1 MiB.");
        }
        return buffer.ToArray();
    }

    private static long? ReadNumber(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) && long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
}

public sealed record RenderedPdf(byte[] Bytes, string FileName, int? PageCount, long? DurationMs);

public sealed class PressroomException(HttpStatusCode statusCode, string title, string? detail, IReadOnlyDictionary<string, string[]>? errors, TimeSpan? retryAfter)
    : Exception(detail is null ? title : $"{title} {detail}")
{
    public HttpStatusCode StatusCode { get; } = statusCode;
    public string? Detail { get; } = detail;
    public IReadOnlyDictionary<string, string[]>? Errors { get; } = errors;
    public TimeSpan? RetryAfter { get; } = retryAfter;
    public string? Code { get; init; }
    public bool? Retryable { get; init; }
}
