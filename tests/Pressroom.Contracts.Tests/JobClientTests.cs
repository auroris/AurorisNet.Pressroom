using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Pressroom.Client;

namespace Pressroom.Contracts.Tests;

public sealed class JobClientTests
{
    private const string Id = "0123456789abcdef0123456789abcdef";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(JobStatus.Queued, "queued")]
    [InlineData(JobStatus.Rendering, "rendering")]
    [InlineData(JobStatus.Succeeded, "succeeded")]
    [InlineData(JobStatus.Failed, "failed")]
    [InlineData(JobStatus.Cancelled, "cancelled")]
    [InlineData(JobStatus.Expired, "expired")]
    public void StatusSerializationIsStrictAndStable(JobStatus status, string text)
    {
        Assert.Equal($"\"{text}\"", JsonSerializer.Serialize(status, JsonDefaults.Options));
        Assert.Equal(status, JsonSerializer.Deserialize<JobStatus>($"\"{text}\"", JsonDefaults.Options));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("\"unknown\"")]
    [InlineData("\"Queued\"")]
    [InlineData("null")]
    public void StatusRejectsNumbersAndNamesItDoesNotKnow(string json)
        => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<JobStatus>(json, JsonDefaults.Options));

    [Fact]
    public async Task SubmitCarriesIdempotencyAndWaitPollsUntilTerminal()
    {
        var polls = 0;
        using var http = Http((message, _) =>
        {
            var path = message.RequestUri!.AbsolutePath;
            Assert.StartsWith("/nested/v1/jobs", path);
            if (message.Method == HttpMethod.Post)
            {
                Assert.Equal("one", Assert.Single(message.Headers.GetValues("Idempotency-Key")));
                return Task.FromResult(Response(JobStatus.Queued, HttpStatusCode.Accepted));
            }
            return Task.FromResult(Response(++polls < 2 ? JobStatus.Rendering : JobStatus.Succeeded));
        });
        var client = new PressroomClient(http);
        Assert.Equal(Id, (await client.SubmitAsync(new() { Html = "hello" }, "one", Token)).Id);
        Assert.Equal(JobStatus.Succeeded, (await client.WaitAsync(Id, Token, TimeSpan.FromSeconds(2))).Status);
        Assert.Equal(2, polls);
    }

    [Fact]
    public async Task WaitDeadlineAndCancellationDoNotDeleteOrResubmit()
    {
        var calls = 0;
        using var http = Http((message, _) =>
        {
            Assert.Equal(HttpMethod.Get, message.Method);
            calls++;
            return Task.FromResult(Response(JobStatus.Queued));
        });
        var client = new PressroomClient(http);
        await Assert.ThrowsAsync<TimeoutException>(() => client.WaitAsync(Id, Token, TimeSpan.FromMilliseconds(50)));
        Assert.Equal(1, calls);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.WaitAsync(Id, cancellation.Token));
    }

    [Fact]
    public async Task ErrorCodeAndRetryableSurviveAndFailuresAreNotRetried()
    {
        var calls = 0;
        using var http = Http((_, _) =>
        {
            calls++;
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            { Content = JsonContent.Create(new JobError(503, "Interrupted", Code: "interrupted", Retryable: true), options: JsonDefaults.Options) };
            response.Content.Headers.ContentType = new("application/problem+json");
            return Task.FromResult(response);
        });
        var error = await Assert.ThrowsAsync<PressroomException>(() => new PressroomClient(http).GetJobAsync(Id, Token));
        Assert.Equal("interrupted", error.Code);
        Assert.True(error.Retryable);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task BadIdentifiersAndIdempotencyKeysNeverReachTransport()
    {
        using var http = Http((_, _) => throw new InvalidOperationException());
        var client = new PressroomClient(http);
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetJobAsync("../info", Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SubmitAsync(new() { Html = "hello" }, "bad key", Token));
    }

    [Fact]
    public async Task BatchNeverExceedsBoundAndDisposingEnumerationCancelsPolling()
    {
        var submits = 0;
        var pollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var http = Http(async (message, token) =>
        {
            if (message.Method == HttpMethod.Post) { Interlocked.Increment(ref submits); return Response(JobStatus.Queued, HttpStatusCode.Accepted); }
            pollStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Response(JobStatus.Queued);
        });
        var client = new PressroomClient(http);
        await using var iterator = client.RenderManyAsync(Enumerable.Range(0, 100).Select(_ => new RenderRequest { Html = "hello" }), 3, cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        var moving = iterator.MoveNextAsync().AsTask();
        await pollStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(3, submits);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => moving);
    }

    [Fact]
    public async Task ListValidatesItsArgumentsAndSendsThemAsTheDocumentedQuery()
    {
        string? sent = null;
        using var http = Http((message, _) =>
        {
            sent = message.RequestUri!.PathAndQuery;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"items":[],"nextAfter":null}""", Encoding.UTF8, "application/json")
            });
        });
        var client = new PressroomClient(http);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.ListJobsAsync(limit: 0, cancellationToken: Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.ListJobsAsync(limit: 101, cancellationToken: Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.ListJobsAsync((JobStatus)99, cancellationToken: Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.ListJobsAsync(after: "../info", cancellationToken: Token));
        Assert.Null(sent);
        var page = await client.ListJobsAsync(JobStatus.Rendering, 100, Id, Token);
        Assert.Empty(page.Items);
        Assert.Null(page.NextAfter);
        Assert.Equal($"/nested/v1/jobs?limit=100&status=rendering&after={Id}", sent);
        await client.ListJobsAsync(cancellationToken: Token);
        Assert.Equal("/nested/v1/jobs?limit=50", sent);
    }

    [Fact]
    public async Task JobDocumentsAndPagesWithMembersTheClientDoesNotKnowAreStillRead()
    {
        // A newer server may add members, also inside the error and the links. Only requests are strict.
        var job = """
            {"id":"ID","status":"failed","createdUtc":"2026-11-02T03:10:00Z","expiresUtc":"2026-11-02T03:20:00Z","fileName":"statement.pdf",
             "priority":"low","attempts":[1,2],
             "error":{"type":"about:blank","title":"Document could not be rendered","status":422,"code":"document","retryable":false,"hint":"Check the selector."},
             "links":{"self":"/v1/jobs/ID","result":"/v1/jobs/ID/result","events":"/v1/jobs/ID/events"}}
            """.Replace("ID", Id);
        using var http = Http((message, _) =>
        {
            var body = message.Method == HttpMethod.Get && message.RequestUri!.Query.Length != 0
                ? "{\"items\":[" + job + "],\"nextAfter\":null,\"total\":1}" : job;
            return Task.FromResult(new HttpResponseMessage(message.Method == HttpMethod.Post ? HttpStatusCode.Accepted : HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        });
        var client = new PressroomClient(http);
        var submitted = await client.SubmitAsync(new() { Html = "hello" }, cancellationToken: Token);
        var polled = await client.GetJobAsync(Id, Token);
        var listed = Assert.Single((await client.ListJobsAsync(cancellationToken: Token)).Items);
        foreach (var read in new[] { submitted, polled, listed })
        {
            Assert.Equal(Id, read.Id);
            Assert.Equal(JobStatus.Failed, read.Status);
            Assert.Equal("statement.pdf", read.FileName);
            Assert.Equal("document", read.Error!.Code);
            Assert.Equal($"/v1/jobs/{Id}/result", read.Links!.Result);
        }
    }

    [Theory]
    [InlineData("ok-status")]
    [InlineData("not-json")]
    [InlineData("invalid-id")]
    public async Task SubmissionAcceptsOnlyA202JobDocument(string defect)
    {
        using var http = Http((_, _) => Task.FromResult(Defective(defect, defect == "ok-status" ? HttpStatusCode.OK : HttpStatusCode.Accepted)));
        await Assert.ThrowsAsync<HttpRequestException>(() => new PressroomClient(http).SubmitAsync(new() { Html = "hello" }, cancellationToken: Token));
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("invalid-id")]
    [InlineData("other-job")]
    public async Task PollAcceptsOnlyTheRequestedJobsDocument(string defect)
    {
        using var http = Http((_, _) => Task.FromResult(Defective(defect, HttpStatusCode.OK)));
        await Assert.ThrowsAsync<HttpRequestException>(() => new PressroomClient(http).GetJobAsync(Id, Token));
    }

    [Theory]
    [InlineData("{\"id\":")]
    [InlineData("<html>Sign in</html>")]
    [InlineData("[]")]
    [InlineData("{\"id\":\"" + Id + "\",\"status\":\"paused\",\"jobId\":5,\"items\":{}}")]
    public async Task MalformedSuccessfulJsonIsAnHttpRequestExceptionThatCarriesTheJsonException(string body)
    {
        using var http = Http((message, _) => Task.FromResult(new HttpResponseMessage(message.Method == HttpMethod.Post ? HttpStatusCode.Accepted : HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }));
        var client = new PressroomClient(http);
        var calls = new Func<Task>[]
        {
            () => client.SubmitAsync(new() { Html = "hello" }, cancellationToken: Token),
            () => client.GetJobAsync(Id, Token),
            () => client.ListJobsAsync(cancellationToken: Token),
            () => client.PrintAsync(new() { Html = "hello", Printer = "office" }, Token)
        };
        foreach (var call in calls)
        {
            // The client guide promises this type, so that callers need not know which JSON library the client uses.
            var failure = await Assert.ThrowsAsync<HttpRequestException>(call);
            Assert.IsAssignableFrom<JsonException>(failure.InnerException);
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"items":null}""")]
    [InlineData("""{"items":[null]}""")]
    [InlineData("""{"items":[{"id":"not-a-job-id"}]}""")]
    public async Task ListAcceptsOnlyAPageOfJobDocuments(string body)
    {
        using var http = Http((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }));
        await Assert.ThrowsAsync<HttpRequestException>(() => new PressroomClient(http).ListJobsAsync(cancellationToken: Token));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task WaitRejectsANonPositiveMaximumBeforePolling(int milliseconds)
    {
        using var http = Http((_, _) => throw new InvalidOperationException("No request should be sent."));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => new PressroomClient(http).WaitAsync(Id, Token, TimeSpan.FromMilliseconds(milliseconds)));
    }

    [Fact]
    public async Task BatchReportsPrinterRequestsAndTransportFailuresAsItems()
    {
        var calls = 0;
        using var http = Http((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromException<HttpResponseMessage>(new HttpRequestException("Connection refused."));
        });
        var requests = new[] { new RenderRequest { Html = "print", Printer = "office" }, new RenderRequest { Html = "pdf" } };
        var results = await CollectAsync(new PressroomClient(http).RenderManyAsync(requests, 2, Token));
        var print = Assert.Single(results, item => item.Request.Printer is not null);
        Assert.Null(print.Pdf);
        Assert.Equal(HttpStatusCode.BadRequest, print.Error!.StatusCode);
        Assert.Equal("invalid_request", print.Error.Code);
        Assert.False(print.Error.Retryable);
        // The server may have accepted the job, so a lost connection says nothing about retrying.
        var lost = Assert.Single(results, item => item.Request.Printer is null);
        Assert.Null(lost.Pdf);
        Assert.Equal("transport", lost.Error!.Code);
        Assert.Null(lost.Error.Retryable);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task BatchReportsAnUnreadableResponseATimeoutAndABrokenBodyAsItemsAndFinishesTheRest()
    {
        const string broken = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        using var http = Http(async (message, token) =>
        {
            var path = message.RequestUri!.AbsolutePath;
            if (message.Method == HttpMethod.Post)
            {
                using var sent = JsonDocument.Parse(await message.Content!.ReadAsStringAsync(token));
                var html = sent.RootElement.GetProperty("html").GetString();
                // Only HttpClient.Timeout ends this request: the batch's own token is never cancelled.
                if (html == "slow") await Task.Delay(Timeout.Infinite, token);
                return html == "unreadable"
                    ? new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("{\"id\":", Encoding.UTF8, "application/json") }
                    : Job(html == "broken" ? broken : Id, JobStatus.Queued, HttpStatusCode.Accepted);
            }
            if (message.Method == HttpMethod.Delete) return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (!path.EndsWith("/result", StringComparison.Ordinal)) return Job(path.Split('/')[^1], JobStatus.Succeeded, HttpStatusCode.OK);
            var pdf = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = path.Contains(broken, StringComparison.Ordinal) ? new StreamContent(new BrokenStream()) : new ByteArrayContent("%PDF-batch"u8.ToArray())
            };
            pdf.Content.Headers.ContentType = new("application/pdf");
            return pdf;
        });
        http.Timeout = TimeSpan.FromMilliseconds(250);
        var requests = new[] { "unreadable", "slow", "broken", "good" }.Select(html => new RenderRequest { Html = html });
        var results = (await CollectAsync(new PressroomClient(http).RenderManyAsync(requests, 4, Token))).ToDictionary(item => item.Request.Html);
        Assert.Equal(4, results.Count);
        foreach (var name in new[] { "unreadable", "slow", "broken" })
        {
            Assert.Null(results[name].Pdf);
            Assert.Equal(HttpStatusCode.BadGateway, results[name].Error!.StatusCode);
            Assert.Equal("transport", results[name].Error!.Code);
            // The server may hold a job for any of them, so none says whether to submit again.
            Assert.Null(results[name].Error!.Retryable);
        }
        Assert.Null(results["good"].Error);
        Assert.Equal("%PDF-batch"u8.ToArray(), results["good"].Pdf!.Bytes);
    }

    [Theory]
    [InlineData(JobStatus.Failed, true, HttpStatusCode.UnprocessableEntity, "document")]
    [InlineData(JobStatus.Expired, false, HttpStatusCode.Gone, "expired")]
    [InlineData(JobStatus.Cancelled, false, HttpStatusCode.Conflict, "cancelled")]
    public async Task BatchMapsUnsuccessfulJobsToAnErrorItemWithoutDownloading(JobStatus status, bool withError, HttpStatusCode expected, string code)
    {
        var sent = new List<string>();
        using var http = Http((message, _) =>
        {
            sent.Add($"{message.Method} {message.RequestUri!.AbsolutePath}");
            if (message.Method == HttpMethod.Post) return Task.FromResult(Response(JobStatus.Queued, HttpStatusCode.Accepted));
            var job = new RenderJob { Id = Id, Status = status, Error = withError ? new JobError(422, "Document could not be rendered", Code: "document", Retryable: false) : null };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(job, options: JsonDefaults.Options) });
        });
        var item = Assert.Single(await CollectAsync(new PressroomClient(http).RenderManyAsync(new[] { new RenderRequest { Html = "hello" } }, 1, Token)));
        Assert.Null(item.Pdf);
        Assert.Equal(expected, item.Error!.StatusCode);
        Assert.Equal(code, item.Error.Code);
        Assert.False(item.Error.Retryable);
        Assert.Equal(new[] { "POST /nested/v1/jobs", $"GET /nested/v1/jobs/{Id}" }, sent);
    }

    [Fact]
    public async Task BatchDownloadsThenDeletesEachSucceededJob()
    {
        var sent = new List<string>();
        using var http = Http((message, _) =>
        {
            var path = message.RequestUri!.AbsolutePath;
            sent.Add($"{message.Method} {path}");
            if (message.Method == HttpMethod.Post) return Task.FromResult(Response(JobStatus.Queued, HttpStatusCode.Accepted));
            if (message.Method == HttpMethod.Delete) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            if (!path.EndsWith("/result", StringComparison.Ordinal)) return Task.FromResult(Response(JobStatus.Succeeded));
            var pdf = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("%PDF-batch"u8.ToArray()) };
            pdf.Content.Headers.ContentType = new("application/pdf");
            return Task.FromResult(pdf);
        });
        var item = Assert.Single(await CollectAsync(new PressroomClient(http).RenderManyAsync(new[] { new RenderRequest { Html = "hello" } }, 1, Token)));
        Assert.Null(item.Error);
        Assert.Equal("%PDF-batch"u8.ToArray(), item.Pdf!.Bytes);
        Assert.Equal(new[] { "POST /nested/v1/jobs", $"GET /nested/v1/jobs/{Id}", $"GET /nested/v1/jobs/{Id}/result", $"DELETE /nested/v1/jobs/{Id}" }, sent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BatchKeepsTheDownloadedPdfWhenTheDeleteAfterItFails(bool connectionLost)
    {
        var deletes = 0;
        using var http = Http((message, _) =>
        {
            var path = message.RequestUri!.AbsolutePath;
            if (message.Method == HttpMethod.Post) return Task.FromResult(Response(JobStatus.Queued, HttpStatusCode.Accepted));
            if (message.Method == HttpMethod.Delete)
            {
                deletes++;
                if (connectionLost) return Task.FromException<HttpResponseMessage>(new HttpRequestException("Connection reset."));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("""{"title":"Service stopping"}""", Encoding.UTF8, "application/problem+json")
                });
            }
            if (!path.EndsWith("/result", StringComparison.Ordinal)) return Task.FromResult(Response(JobStatus.Succeeded));
            var pdf = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("%PDF-batch"u8.ToArray()) };
            pdf.Content.Headers.ContentType = new("application/pdf");
            return Task.FromResult(pdf);
        });
        var item = Assert.Single(await CollectAsync(new PressroomClient(http).RenderManyAsync(new[] { new RenderRequest { Html = "hello" } }, 1, Token)));
        // The delete only frees server storage early. Its failure must not cost the caller a finished PDF.
        Assert.Null(item.Error);
        Assert.Equal("%PDF-batch"u8.ToArray(), item.Pdf!.Bytes);
        Assert.Equal(1, deletes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1025)]
    public async Task BatchRejectsAnInFlightBoundOutsideOneTo1024(int maxInFlight)
    {
        using var http = Http((_, _) => throw new InvalidOperationException("No request should be sent."));
        await using var iterator = new PressroomClient(http).RenderManyAsync(new[] { new RenderRequest { Html = "hello" } }, maxInFlight, Token).GetAsyncEnumerator(Token);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => iterator.MoveNextAsync().AsTask());
    }

    private static async Task<List<RenderManyResult>> CollectAsync(IAsyncEnumerable<RenderManyResult> items)
    {
        var results = new List<RenderManyResult>();
        await foreach (var item in items) results.Add(item);
        return results;
    }

    /// <summary>A job response with one thing wrong: a media type that is not JSON, a malformed id, or another job's id.</summary>
    private static HttpResponseMessage Defective(string defect, HttpStatusCode code)
    {
        var id = defect switch { "invalid-id" => "not-a-job-id", "other-job" => new string('f', 32), _ => Id };
        var response = new HttpResponseMessage(code) { Content = JsonContent.Create(new RenderJob { Id = id }, options: JsonDefaults.Options) };
        if (defect == "not-json") response.Content.Headers.ContentType = new("text/html");
        return response;
    }

    private static HttpResponseMessage Job(string id, JobStatus status, HttpStatusCode code)
        => new(code) { Content = JsonContent.Create(new RenderJob { Id = id, Status = status }, options: JsonDefaults.Options) };

    /// <summary>A response body whose connection is lost while it is read.</summary>
    private sealed class BrokenStream : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("The response ended prematurely.");
        public override int Read(Span<byte> buffer) => throw new IOException("The response ended prematurely.");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new IOException("The response ended prematurely."));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromException<int>(new IOException("The response ended prematurely."));
        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
            => Task.FromException(new IOException("The response ended prematurely."));
    }

    private static HttpResponseMessage Response(JobStatus status, HttpStatusCode code = HttpStatusCode.OK)
    {
        var response = new HttpResponseMessage(code) { Content = JsonContent.Create(new RenderJob { Id = Id, Status = status }, options: JsonDefaults.Options) };
        response.Headers.RetryAfter = new(TimeSpan.Zero);
        return response;
    }
    private static HttpClient Http(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback)
        => new(new Handler(callback)) { BaseAddress = new("https://example.invalid/nested/") };
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => callback(request, cancellationToken);
    }
}
