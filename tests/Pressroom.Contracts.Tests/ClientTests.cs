using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Pressroom.Client;

namespace Pressroom.Contracts.Tests;

public sealed class ClientTests
{
    private const string JobId = "0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task PrintSendsPrinterAndReadsSubmissionReceipt()
    {
        using var http = CreateClient(async (request, cancellation) =>
        {
            Assert.Equal("https://example.invalid/pressroom/v1/render", request.RequestUri!.AbsoluteUri);
            Assert.Equal("application/json", Assert.Single(request.Headers.Accept).MediaType);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellation));
            Assert.Equal("office", body.RootElement.GetProperty("printer").GetString());
            return new HttpResponseMessage(HttpStatusCode.Accepted)
            {
                Content = new StringContent("""{"jobId":"job-1","printer":"office","status":"submitted","pageCount":2}""", Encoding.UTF8, "application/json")
            };
        });
        var result = await new PressroomClient(http).PrintAsync(new() { Html = "<p>Print</p>", Printer = "office" }, TestContext.Current.CancellationToken);
        Assert.Equal(new PrintJobResult("job-1", "office", "submitted", 2), result);
    }

    [Fact]
    public async Task PdfMethodsRejectPrinterBeforeAnyRequestAndPrintRequiresPrinter()
    {
        using var http = CreateClient((_, _) => throw new InvalidOperationException("No request should be sent."));
        var client = new PressroomClient(http);
        await Assert.ThrowsAsync<ArgumentException>(() => client.RenderAsync(new() { Html = "test", Printer = "office" }, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => client.RenderStreamAsync(new() { Html = "test", Printer = "office" }, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => client.PrintAsync(new() { Html = "test" }, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => client.PrintAsync(new() { Html = "test", Printer = "" }, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PrintFailuresArePreservedAndNeverRetried()
    {
        var calls = 0;
        using var http = CreateClient((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                Content = new StringContent("""{"title":"Print submission failed","detail":"Check the queue before retrying."}""", Encoding.UTF8, "application/problem+json")
            });
        });
        var error = await Assert.ThrowsAsync<PressroomException>(() => new PressroomClient(http).PrintAsync(new() { Html = "test", Printer = "office" }, TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.BadGateway, error.StatusCode);
        Assert.Equal("Check the queue before retrying.", error.Detail);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task PrintRejectsPdfResponse()
    {
        using var http = CreateClient((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("%PDF", Encoding.ASCII, "application/pdf")
        }));
        await Assert.ThrowsAsync<HttpRequestException>(() => new PressroomClient(http).PrintAsync(new() { Html = "test", Printer = "office" }, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StreamingInterfaceLeavesPdfUnreadAndOwnsItsLifetime()
    {
        var stream = new TrackingStream("%PDF-stream"u8.ToArray());
        using var http = CreateClient((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
            response.Content.Headers.ContentType = new("application/pdf");
            return Task.FromResult(response);
        });
        IPdfRenderer renderer = new PressroomClient(http);
        var result = await renderer.RenderAsync(new RenderRequest { Html = "<p>Stream</p>" }, TestContext.Current.CancellationToken);
        Assert.True(result.PdfStream.CanRead);
        Assert.Equal(0, stream.Position);
        Assert.False(stream.WasDisposed);
        await result.DisposeAsync();
        Assert.True(stream.WasDisposed);
    }

    [Fact]
    public async Task RenderUsesConfiguredApplicationPathAndReadsPdfMetadata()
    {
        using var http = CreateClient(async (request, cancellation) =>
        {
            Assert.Equal("https://example.invalid/pressroom/v1/render", request.RequestUri!.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
            using var payload = JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellation));
            Assert.Equal("<p>Résumé</p>", payload.RootElement.GetProperty("html").GetString());
            Assert.False(payload.RootElement.TryGetProperty("disposition", out _));
            var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("%PDF-test"u8.ToArray()) };
            result.Content.Headers.ContentType = new("application/pdf");
            result.Content.Headers.ContentDisposition = new("attachment") { FileNameStar = "résumé.pdf" };
            result.Headers.Add("X-Render-Pages", "2");
            result.Headers.Add("X-Render-Duration-Ms", "153");
            return result;
        });
        var pdf = await new PressroomClient(http).RenderAsync(new() { Html = "<p>Résumé</p>" }, TestContext.Current.CancellationToken);
        Assert.Equal("%PDF-test", Encoding.UTF8.GetString(pdf.Bytes));
        Assert.Equal("résumé.pdf", pdf.FileName);
        Assert.Equal(2, pdf.PageCount);
        Assert.Equal(153, pdf.DurationMs);
    }

    [Fact]
    public async Task ProblemDetailsAndRetryAfterSurviveInTypedException()
    {
        using var http = CreateClient((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("""{"title":"Renderer unavailable","detail":"Try again shortly."}""", Encoding.UTF8, "application/problem+json")
            };
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(2));
            return Task.FromResult(response);
        });
        var failure = await Assert.ThrowsAsync<PressroomException>(() => new PressroomClient(http).RenderAsync(new() { Html = "hello" }, TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(2), failure.RetryAfter);
        Assert.Equal("Try again shortly.", failure.Detail);
    }

    [Fact]
    public async Task HostGeneratedNonJsonErrorRetainsHttpStatus()
    {
        using var http = CreateClient((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge)
        {
            Content = new StringContent("<html>IIS request too large</html>", Encoding.UTF8, "text/html")
        }));
        var failure = await Assert.ThrowsAsync<PressroomException>(() => new PressroomClient(http).RenderAsync(new() { Html = "hello" }, TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, failure.StatusCode);
    }

    [Fact]
    public async Task PrinterDiscoveryRejectsOversizedResponses()
    {
        using var http = CreateClient((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[1024 * 1024 + 1])
        }));
        await Assert.ThrowsAsync<HttpRequestException>(() => new PressroomClient(http).ListPrintersAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UnreadyServiceIsFalseForCallerOwnedFallback()
    {
        using var http = CreateClient((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        Assert.False(await new PressroomClient(http).IsReadyAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CancellationReachesHttpTransport()
    {
        using var cts = new CancellationTokenSource();
        using var http = CreateClient(async (_, token) =>
        {
            await cts.CancelAsync();
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new PressroomClient(http).RenderAsync(new() { Html = "hello" }, cts.Token));
    }

    [Fact]
    public async Task PrintAcceptsAReceiptThatNamesThePrinterInAnotherLetterCase()
    {
        using var http = CreateClient((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted)
        {
            Content = new StringContent("""{"jobId":"job-1","printer":"OFFICE","status":"submitted","pageCount":1}""", Encoding.UTF8, "application/json")
        }));
        var result = await new PressroomClient(http).PrintAsync(new() { Html = "<p>Print</p>", Printer = "office" }, TestContext.Current.CancellationToken);
        Assert.Equal("OFFICE", result.Printer);
    }

    [Fact]
    public async Task PrintReadsAReceiptWithAMemberTheClientDoesNotKnow()
    {
        // A newer server may add members. Only requests are strict.
        using var http = CreateClient((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted)
        {
            Content = new StringContent("""{"jobId":"job-1","printer":"office","status":"submitted","pageCount":2,"tray":"upper"}""", Encoding.UTF8, "application/json")
        }));
        var result = await new PressroomClient(http).PrintAsync(new() { Html = "<p>Print</p>", Printer = "office" }, TestContext.Current.CancellationToken);
        Assert.Equal(new PrintJobResult("job-1", "office", "submitted", 2), result);
    }

    [Theory]
    [InlineData("""{"jobId":"","printer":"office","status":"submitted","pageCount":2}""")]
    [InlineData("""{"jobId":"job-1","printer":"office","status":"queued","pageCount":2}""")]
    [InlineData("""{"jobId":"job-1","printer":"reception","status":"submitted","pageCount":2}""")]
    [InlineData("""{"jobId":"job-1","printer":"office","status":"submitted","pageCount":0}""")]
    [InlineData("null")]
    public async Task PrintRejectsAnImplausibleReceipt(string receipt)
    {
        using var http = CreateClient((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted)
        {
            Content = new StringContent(receipt, Encoding.UTF8, "application/json")
        }));
        await Assert.ThrowsAsync<HttpRequestException>(() => new PressroomClient(http).PrintAsync(new() { Html = "test", Printer = "office" }, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("..\\..\\evil.exe", "_.._evil.exe.pdf")]
    [InlineData("/etc/cron.d/job", "_etc_cron.d_job.pdf")]
    [InlineData("NUL", "_NUL.pdf")]
    public async Task ServerSuppliedFileNameIsSanitized(string supplied, string expected)
    {
        using var http = CreateClient((_, _) => Task.FromResult(Pdf(response =>
            response.Content.Headers.ContentDisposition = new("attachment") { FileNameStar = supplied })));
        var client = new PressroomClient(http);
        Assert.Equal(expected, (await client.RenderAsync(new() { Html = "hello" }, TestContext.Current.CancellationToken)).FileName);
        Assert.Equal(expected, (await client.DownloadAsync(JobId, TestContext.Current.CancellationToken)).FileName);
    }

    [Fact]
    public async Task FileNameFallsBackToThePlainParameterAndThenToTheRequest()
    {
        ContentDispositionHeaderValue? disposition = new("attachment") { FileName = "\"orders 2026.pdf\"" };
        using var http = CreateClient((_, _) => Task.FromResult(Pdf(response => response.Content.Headers.ContentDisposition = disposition)));
        var client = new PressroomClient(http);
        var request = new RenderRequest { Html = "hello", FileName = "requested" };
        Assert.Equal("orders 2026.pdf", (await client.RenderAsync(request, TestContext.Current.CancellationToken)).FileName);
        disposition = null;
        Assert.Equal("requested.pdf", (await client.RenderAsync(request, TestContext.Current.CancellationToken)).FileName);
        Assert.Equal("document.pdf", (await client.DownloadAsync(JobId, TestContext.Current.CancellationToken)).FileName);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData("99999999999")]
    public async Task UnusablePageCountsBecomeNullWithoutLosingThePdf(string pages)
    {
        using var http = CreateClient((_, _) => Task.FromResult(Pdf(response => response.Headers.TryAddWithoutValidation("X-Render-Pages", pages))));
        var client = new PressroomClient(http);
        var rendered = await client.RenderAsync(new() { Html = "hello" }, TestContext.Current.CancellationToken);
        Assert.Null(rendered.PageCount);
        Assert.Equal("%PDF-test", Encoding.UTF8.GetString(rendered.Bytes));
        Assert.Null((await client.DownloadAsync(JobId, TestContext.Current.CancellationToken)).PageCount);
    }

    [Fact]
    public async Task SuccessfulNonPdfResponseThrowsAndReleasesTheResponse()
    {
        var rendered = new TrackingStream("<html>Sign in</html>"u8.ToArray());
        var downloaded = new TrackingStream("<html>Sign in</html>"u8.ToArray());
        using var http = CreateClient((request, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(request.Method == HttpMethod.Post ? rendered : downloaded) };
            response.Content.Headers.ContentType = new("text/html");
            return Task.FromResult(response);
        });
        var client = new PressroomClient(http);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.RenderStreamAsync(new() { Html = "hello" }, TestContext.Current.CancellationToken));
        Assert.True(rendered.WasDisposed);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.DownloadStreamAsync(JobId, TestContext.Current.CancellationToken));
        Assert.True(downloaded.WasDisposed);
    }

    [Fact]
    public async Task ValidationErrorsSurviveInTypedException()
    {
        using var http = CreateClient((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"title":"Invalid request","errors":{"options.scale":["Scale must be between 0.1 and 2."]}}""", Encoding.UTF8, "application/problem+json")
        }));
        var failure = await Assert.ThrowsAsync<PressroomException>(() => new PressroomClient(http).RenderAsync(new() { Html = "hello" }, TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.BadRequest, failure.StatusCode);
        Assert.Equal("Invalid request", failure.Message);
        Assert.Equal("Scale must be between 0.1 and 2.", Assert.Single(failure.Errors!["options.scale"]));
    }

    [Theory]
    [InlineData("<html>Bad gateway</html>")]
    [InlineData("""{"title":"Invalid request","errors":{"html":5}}""")]
    [InlineData("""["not","an","object"]""")]
    [InlineData("null")]
    public async Task UnreadableProblemBodyStillReportsTheHttpStatus(string body)
    {
        using var http = CreateClient((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/problem+json")
        }));
        var failure = await Assert.ThrowsAsync<PressroomException>(() => new PressroomClient(http).RenderAsync(new() { Html = "hello" }, TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.BadGateway, failure.StatusCode);
        Assert.Null(failure.Errors);
    }

    [Fact]
    public async Task OversizedProblemBodyStillReportsTheHttpStatus()
    {
        using var http = CreateClient((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new ByteArrayContent(new byte[1024 * 1024 + 1]) };
            response.Content.Headers.ContentType = new("application/problem+json");
            return Task.FromResult(response);
        });
        var failure = await Assert.ThrowsAsync<PressroomException>(() => new PressroomClient(http).RenderAsync(new() { Html = "hello" }, TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.BadGateway, failure.StatusCode);
    }

    [Fact]
    public async Task RetryAfterDateBecomesANonNegativeDelay()
    {
        var date = DateTimeOffset.UtcNow.AddHours(1);
        using var http = CreateClient((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(date);
            return Task.FromResult(response);
        });
        var client = new PressroomClient(http);
        var later = await Assert.ThrowsAsync<PressroomException>(() => client.RenderAsync(new() { Html = "hello" }, TestContext.Current.CancellationToken));
        Assert.InRange(later.RetryAfter!.Value, TimeSpan.FromMinutes(59), TimeSpan.FromHours(1));
        date = DateTimeOffset.UtcNow.AddHours(-1);
        var passed = await Assert.ThrowsAsync<PressroomException>(() => client.RenderAsync(new() { Html = "hello" }, TestContext.Current.CancellationToken));
        Assert.Equal(TimeSpan.Zero, passed.RetryAfter);
    }

    [Fact]
    public async Task PrinterDiscoveryReturnsDistinctSortedIdentifiers()
    {
        using var http = CreateClient((request, _) =>
        {
            Assert.Equal("https://example.invalid/pressroom/v1/printers", request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"printers":["shipping","Office","office"]}""", Encoding.UTF8, "application/json")
            });
        });
        Assert.Equal(new[] { "Office", "shipping" }, await new PressroomClient(http).ListPrintersAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"printers":"office"}""")]
    [InlineData("""{"printers":["two words"]}""")]
    [InlineData("""{"printers":[5]}""")]
    [InlineData("""{"printers":["office"]""")]
    [InlineData("<html>Sign in</html>")]
    public async Task PrinterDiscoveryRejectsMalformedLists(string body)
    {
        using var http = CreateClient((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }));
        // The client guide promises HttpRequestException for a successful response that is not the expected JSON.
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => new PressroomClient(http).ListPrintersAsync(TestContext.Current.CancellationToken));
        Assert.IsAssignableFrom<JsonException>(failure.InnerException);
    }

    [Fact]
    public async Task PrinterDiscoveryCountsBytesWhenTheLengthIsUnknown()
    {
        var body = new byte[1024 * 1024 + 1];
        Array.Fill(body, (byte)' ');
        """{"printers":["office"]}"""u8.CopyTo(body);
        var length = body.Length;
        using var http = CreateClient((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new ForwardOnlyStream(body, length))
        }));
        var client = new PressroomClient(http);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.ListPrintersAsync(TestContext.Current.CancellationToken));
        // Exactly one mebibyte is still read.
        length--;
        Assert.Equal(new[] { "office" }, await client.ListPrintersAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ProbeStopsAtAnUnhealthyServiceAndOtherwiseReportsPrinterAccess()
    {
        var paths = new List<string>();
        var health = HttpStatusCode.ServiceUnavailable;
        using var http = CreateClient((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            paths.Add(path);
            return Task.FromResult(new HttpResponseMessage(path.EndsWith("/v1/health", StringComparison.Ordinal) ? health : HttpStatusCode.Unauthorized));
        });
        var client = new PressroomClient(http);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await client.ProbeAsync(checkPrinters: true, TestContext.Current.CancellationToken));
        Assert.Equal(new[] { "/pressroom/v1/health" }, paths);
        health = HttpStatusCode.OK;
        Assert.Equal(HttpStatusCode.OK, await client.ProbeAsync(checkPrinters: false, TestContext.Current.CancellationToken));
        Assert.Equal(new[] { "/pressroom/v1/health", "/pressroom/v1/health" }, paths);
        Assert.Equal(HttpStatusCode.Unauthorized, await client.ProbeAsync(checkPrinters: true, TestContext.Current.CancellationToken));
        Assert.Equal(new[] { "/pressroom/v1/health", "/pressroom/v1/health", "/pressroom/v1/health", "/pressroom/v1/printers" }, paths);
    }

    [Fact]
    public async Task ReadyServiceIsTrueAndAnUnexpectedStatusIsNotAnAnswer()
    {
        var status = HttpStatusCode.OK;
        using var http = CreateClient((_, _) => Task.FromResult(new HttpResponseMessage(status)));
        var client = new PressroomClient(http);
        Assert.True(await client.IsReadyAsync(TestContext.Current.CancellationToken));
        // The health route needs no key and answers 200 or 503, so any other status comes from something else.
        foreach (var unexpected in new[] { HttpStatusCode.InternalServerError, HttpStatusCode.Unauthorized, HttpStatusCode.NotFound })
        {
            status = unexpected;
            var failure = await Assert.ThrowsAsync<PressroomException>(() => client.IsReadyAsync(TestContext.Current.CancellationToken));
            Assert.Equal(unexpected, failure.StatusCode);
        }
    }

    [Fact]
    public async Task PrinterDiscoveryFailureCarriesTheStatusAndProblemDetails()
    {
        var problem = true;
        using var http = CreateClient((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (problem)
                response.Content = new StringContent("""{"title":"Authentication required","detail":"Send a valid X-Api-Key."}""", Encoding.UTF8, "application/problem+json");
            return Task.FromResult(response);
        });
        var client = new PressroomClient(http);
        var failure = await Assert.ThrowsAsync<PressroomException>(() => client.ListPrintersAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.Unauthorized, failure.StatusCode);
        Assert.Equal("Send a valid X-Api-Key.", failure.Detail);
        Assert.StartsWith("Authentication required", failure.Message);
        // Without a problem body the status still arrives, and the message names the call.
        problem = false;
        failure = await Assert.ThrowsAsync<PressroomException>(() => client.ListPrintersAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.Unauthorized, failure.StatusCode);
        Assert.Contains("printer list", failure.Message);
    }

    private static HttpResponseMessage Pdf(Action<HttpResponseMessage>? configure = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("%PDF-test"u8.ToArray()) };
        response.Content.Headers.ContentType = new("application/pdf");
        configure?.Invoke(response);
        return response;
    }

    private static HttpClient CreateClient(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        => new(new Handler(handler)) { BaseAddress = new("https://example.invalid/pressroom/") };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private sealed class TrackingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public bool WasDisposed { get; private set; }
        protected override void Dispose(bool disposing) { WasDisposed = true; base.Dispose(disposing); }
    }

    /// <summary>A response body of unknown length, as a chunked response is.</summary>
    private sealed class ForwardOnlyStream(byte[] bytes, int length) : Stream
    {
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = Math.Min(count, length - _position);
            bytes.AsSpan(_position, read).CopyTo(buffer.AsSpan(offset, read));
            _position += read;
            return read;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
