using System.Text.Json;
using Pressroom.Contracts;

namespace Pressroom.Contracts.Tests;

public sealed class ContractTests
{
    [Fact]
    public void MinimalStaticHtmlNeedsNoReadinessFlag()
    {
        var request = JsonSerializer.Deserialize<RenderRequest>("""{"html":"<!doctype html><html><body>Bonjour</body></html>"}""", JsonDefaults.Options)!;
        Assert.Empty(RequestValidator.Validate(request));
        Assert.Null(request.Options!.Readiness!.Function);
        Assert.Null(request.Options.TimeoutMs);
        Assert.True(request.Options.JavaScript);
        Assert.True(request.Options.Tagged);
    }

    [Theory]
    [InlineData("""{"html":"hello","optinos":{}}""")]
    [InlineData("""{"html":"hello","options":{"scsale":1}}""")]
    [InlineData("""{"html":"hello","options":{"pageSize":{"width":"8in","height":"11in","unit":"in"}}}""")]
    [InlineData("""{"html":"hello","options":{"pageSize":{"width":"8in","width":"9in","height":"11in"}}}""")]
    [InlineData("""{"html":"hello","options":{"scale":"1"}}""")]
    [InlineData("""{"html":"hello","disposition":"inline"}""")]
    [InlineData("""{"HTML":"hello"}""")]
    public void UnknownOrAmbiguousJsonIsRejected(string json)
        => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<RenderRequest>(json, JsonDefaults.Options));

    [Theory]
    [InlineData("Letter")]
    [InlineData("Legal")]
    [InlineData("Tabloid")]
    [InlineData("A3")]
    [InlineData("A4")]
    [InlineData("A5")]
    public void NamedSizesRoundTrip(string name)
    {
        var request = new RenderRequest { Html = "hello", Options = new() { PageSize = PageSize.Named(name) } };
        var json = JsonSerializer.Serialize(request, JsonDefaults.Options);
        var copy = JsonSerializer.Deserialize<RenderRequest>(json, JsonDefaults.Options)!;
        Assert.Equal(name, copy.Options!.PageSize!.Name);
        Assert.Empty(RequestValidator.Validate(copy));
    }

    [Fact]
    public void CustomDimensionsRoundTrip()
    {
        var request = new RenderRequest { Html = "hello", Options = new() { PageSize = PageSize.Custom("8.5in", "11in") } };
        var copy = JsonSerializer.Deserialize<RenderRequest>(JsonSerializer.Serialize(request, JsonDefaults.Options), JsonDefaults.Options)!;
        Assert.Equal("8.5in", copy.Options!.PageSize!.Width);
        Assert.Equal("11in", copy.Options.PageSize.Height);
        Assert.Empty(RequestValidator.Validate(copy));
    }

    [Theory]
    [InlineData("-1in")]
    [InlineData("0in")]
    [InlineData("20em")]
    [InlineData("201in")]
    [InlineData("NaNin")]
    [InlineData("1in;background:red")]
    public void InvalidDimensionsAreFieldErrors(string width)
    {
        var request = new RenderRequest { Html = "hello", Options = new() { PageSize = PageSize.Custom(width, "11in") } };
        Assert.Contains("options.pageSize.width", RequestValidator.Validate(request));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.09)]
    [InlineData(2.01)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidScaleIsRejected(double scale)
        => Assert.Contains("options.scale", RequestValidator.Validate(new() { Html = "hello", Options = new() { Scale = scale } }));

    [Fact]
    public void ReadinessCannotWaitForJavaScriptWhenDisabled()
    {
        var errors = RequestValidator.Validate(new()
        {
            Html = "hello",
            Options = new() { JavaScript = false, Readiness = new() { Function = "window.readyToPrint === true" } }
        });
        Assert.Contains("options.readiness.function", errors);
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("{\"javaScript\":false}", false)]
    [InlineData("{\"javaScript\":true}", true)]
    public void JavaScriptRequestOptionAllowsAnExplicitOptOut(string json, bool expected)
    {
        var options = JsonSerializer.Deserialize<RenderOptions>(json, JsonDefaults.Options)!;
        Assert.Equal(expected, options.JavaScript);
        var request = new RenderRequest { Html = "<p>Chart</p>", Options = options with
        {
            Readiness = new() { Function = "window.readyToPrint === true" }
        } };
        Assert.Equal(!expected, RequestValidator.Validate(request).ContainsKey("options.readiness.function"));
    }

    [Fact]
    public void MarginsCannotConsumeTheWholePrintablePage()
    {
        var request = new RenderRequest
        {
            Html = "hello", Options = new() { PageSize = PageSize.Named("Letter"), Margins = new() { Top = "6in", Bottom = "6in" } }
        };
        Assert.Contains("options.margins", RequestValidator.Validate(request));
        // CSS can choose a different page box, so this relation cannot be inferred from Letter.
        Assert.DoesNotContain("options.margins", RequestValidator.Validate(request with { Options = request.Options with { PreferCssPageSize = true } }));
    }

    [Fact]
    public void ReadinessDelayFitsInSharedBudget()
        => Assert.Contains("options.readiness.delayMs", RequestValidator.Validate(new()
        {
            Html = "hello", Options = new() { Readiness = new() { TimeoutMs = 100, DelayMs = 101 } }
        }));

    [Fact]
    public void NullNestedOptionsReturnErrorsInsteadOfNullReferenceExceptions()
    {
        Assert.Contains("options", RequestValidator.Validate(new() { Html = "hello", Options = null }));
        var errors = RequestValidator.Validate(new() { Html = "hello", Options = new() { Margins = null, Readiness = null } });
        Assert.Contains("options.margins", errors);
        Assert.Contains("options.readiness", errors);
    }

    [Fact]
    public void CallerTimeoutCannotExceedServerMaximum()
        => Assert.Contains("options.timeoutMs", RequestValidator.Validate(new() { Html = "hello", Options = new() { TimeoutMs = 5001 } }, 5000));

    [Theory]
    [InlineData("../../CON", "_.._CON.pdf")]
    [InlineData("CON", "_CON.pdf")]
    [InlineData("folder\\orders.pdf", "folder_orders.pdf")]
    [InlineData("orders\r\nX-Test: bad.pdf", "orders__X-Test_ bad.pdf")]
    [InlineData("   ", "document.pdf")]
    [InlineData("résumé", "résumé.pdf")]
    [InlineData("report.PDF", "report.PDF")]
    [InlineData("...", "document.pdf")]
    [InlineData("LPT1.txt", "_LPT1.txt.pdf")]
    [InlineData("a<b>c:d|e?f*g\"h", "a_b_c_d_e_f_g_h.pdf")]
    public void AttachmentNamesAreSafeOnWindowsAndInHeaders(string input, string expected)
        => Assert.Equal(expected, RequestValidator.SanitizeFileName(input));

    [Fact]
    public void AttachmentNamesAreCutAtOneHundredTwentyCharactersWithoutSplittingAPair()
    {
        Assert.Equal(new string('a', 120) + ".pdf", RequestValidator.SanitizeFileName(new string('a', 200)));
        // An emoji is two UTF-16 units: it is kept whole when it fits and dropped whole when it does not.
        Assert.Equal(new string('a', 118) + "\U0001F600.pdf", RequestValidator.SanitizeFileName(new string('a', 118) + "\U0001F600tail"));
        Assert.Equal(new string('a', 119) + ".pdf", RequestValidator.SanitizeFileName(new string('a', 119) + "\U0001F600tail"));
    }

    [Theory]
    [InlineData(99, false)]
    [InlineData(100, true)]
    [InlineData(60000, true)]
    [InlineData(60001, false)]
    public void TimeoutMustBeBetweenOneHundredMillisecondsAndTheMaximum(int timeoutMs, bool valid)
        => Assert.Equal(!valid, RequestValidator.Validate(new() { Html = "hello", Options = new() { TimeoutMs = timeoutMs } }).ContainsKey("options.timeoutMs"));

    [Theory]
    [InlineData("0mm", true)]
    [InlineData(".5in", true)]
    [InlineData("2.54cm", true)]
    [InlineData("200in", true)]
    [InlineData("19200px", true)]
    [InlineData("000000000000000000000000000001in", true)]
    [InlineData("0000000000000000000000000000001in", false)]
    [InlineData("200.01in", false)]
    [InlineData("19201px", false)]
    [InlineData("1e2in", false)]
    [InlineData("+1in", false)]
    [InlineData(" 1in", false)]
    [InlineData("1in\n", false)]
    [InlineData("1IN", false)]
    [InlineData("1 in", false)]
    [InlineData("1.in", false)]
    [InlineData("1", false)]
    [InlineData("", false)]
    public void MarginLengthsAcceptEachUnitUpToTwoHundredInches(string length, bool valid)
        => Assert.Equal(!valid, RequestValidator.Validate(new() { Html = "hello", Options = new() { Margins = new() { Top = length } } }).ContainsKey("options.margins.top"));

    [Fact]
    public void LandscapeSwapsThePaperBeforeCheckingMargins()
    {
        static Dictionary<string, string[]> Errors(PageMargins margins, bool landscape) => RequestValidator.Validate(new()
        {
            Html = "hello", Options = new() { PageSize = PageSize.Named("Letter"), Landscape = landscape, Margins = margins }
        });
        var sides = new PageMargins { Left = "4.5in", Right = "4.5in" };
        var ends = new PageMargins { Top = "4.5in", Bottom = "4.5in" };
        Assert.Contains("options.margins", Errors(sides, landscape: false));
        Assert.DoesNotContain("options.margins", Errors(sides, landscape: true));
        Assert.DoesNotContain("options.margins", Errors(ends, landscape: false));
        Assert.Contains("options.margins", Errors(ends, landscape: true));
    }

    [Theory]
    [InlineData("3in", true)]
    [InlineData("2.9in", false)]
    public void MarginsAreCheckedAgainstCustomPaper(string topAndBottom, bool rejected)
    {
        var request = new RenderRequest
        {
            Html = "hello",
            Options = new() { PageSize = PageSize.Custom("4in", "6in"), Margins = new() { Top = topAndBottom, Bottom = topAndBottom, Left = "0in", Right = "0in" } }
        };
        Assert.Equal(rejected, RequestValidator.Validate(request).ContainsKey("options.margins"));
    }

    [Fact]
    public void NamedSizesIgnoreLetterCaseAndExcludeDimensions()
    {
        static Dictionary<string, string[]> Errors(PageSize size, PageMargins? margins = null)
            => RequestValidator.Validate(new() { Html = "hello", Options = new() { PageSize = size, Margins = margins ?? new() } });
        Assert.Empty(Errors(PageSize.Named("a4")));
        Assert.Empty(Errors(PageSize.Named("LETTER")));
        Assert.Contains("options.pageSize", Errors(PageSize.Named("B5")));
        Assert.Contains("options.pageSize", Errors(new PageSize { Name = "A4", Width = "1in" }));
        // A name in another letter case still selects its paper for the margin check.
        Assert.Contains("options.margins", Errors(PageSize.Named("letter"), new() { Top = "6in", Bottom = "6in" }));
    }

    [Fact]
    public void ReadinessLimitsAreEnforced()
    {
        static Dictionary<string, string[]> Errors(ReadinessOptions readiness)
            => RequestValidator.Validate(new() { Html = "hello", Options = new() { Readiness = readiness } });
        Assert.Empty(Errors(new() { Selector = new string('a', 4096), Function = new string('1', 16384), TimeoutMs = 60000, DelayMs = 60000 }));
        Assert.Contains("options.readiness.selector", Errors(new() { Selector = "" }));
        Assert.Contains("options.readiness.selector", Errors(new() { Selector = " " }));
        Assert.Contains("options.readiness.selector", Errors(new() { Selector = new string('a', 4097) }));
        Assert.Contains("options.readiness.function", Errors(new() { Function = " " }));
        Assert.Contains("options.readiness.function", Errors(new() { Function = new string('1', 16385) }));
        Assert.Contains("options.readiness.timeoutMs", Errors(new() { TimeoutMs = 0 }));
        Assert.Contains("options.readiness.timeoutMs", Errors(new() { TimeoutMs = 60001 }));
        Assert.Contains("options.readiness.delayMs", Errors(new() { DelayMs = -1 }));
    }

    [Theory]
    [InlineData("fr-CA", "UTC", null)]
    [InlineData("en", "Etc/UTC", null)]
    [InlineData("fr-CA", "Europe/Paris", null)]
    [InlineData("", "UTC", "options.locale")]
    [InlineData(" ", "UTC", "options.locale")]
    [InlineData("fr-CA", "", "options.timeZone")]
    [InlineData("fr-CA", "Not/AZone", "options.timeZone")]
    public void LocaleAndTimeZoneMustBeRecognized(string locale, string timeZone, string? rejectedField)
    {
        var errors = RequestValidator.Validate(new() { Html = "hello", Options = new() { Locale = locale, TimeZone = timeZone } });
        Assert.Equal(rejectedField is null ? Array.Empty<string>() : new[] { rejectedField }, errors.Keys);
    }

    [Fact]
    public void LocaleAndTimeZoneNamesHaveAMaximumLength()
    {
        var errors = RequestValidator.Validate(new() { Html = "hello", Options = new() { Locale = new string('a', 65), TimeZone = new string('a', 129) } });
        Assert.Contains("options.locale", errors);
        Assert.Contains("options.timeZone", errors);
    }

    [Fact]
    public void PageSizeObjectsWithMissingPartsBecomeFieldErrors()
    {
        static RenderRequest Parse(string pageSize)
            => JsonSerializer.Deserialize<RenderRequest>("{\"html\":\"hello\",\"options\":{\"pageSize\":" + pageSize + "}}", JsonDefaults.Options)!;
        var empty = RequestValidator.Validate(Parse("{}"));
        Assert.Contains("options.pageSize.width", empty);
        Assert.Contains("options.pageSize.height", empty);
        var partial = RequestValidator.Validate(Parse("""{"width":"8in"}"""));
        Assert.DoesNotContain("options.pageSize.width", partial);
        Assert.Contains("options.pageSize.height", partial);
        Assert.Null(Parse("null").Options!.PageSize);
        foreach (var json in new[] { "5", "true", "[]", """{"width":8,"height":"11in"}""" })
            Assert.Throws<JsonException>(() => Parse(json));
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(new PageSize { Name = "A4", Width = "1in" }, JsonDefaults.Options));
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef", true)]
    [InlineData("0123456789abcdef0123456789abcde", false)]
    [InlineData("0123456789abcdef0123456789abcdef0", false)]
    [InlineData("0123456789ABCDEF0123456789ABCDEF", false)]
    [InlineData("0123456789abcdef0123456789abcdeg", false)]
    [InlineData("../../../../../../../../../../ab", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void JobIdentifiersAreExactlyThirtyTwoLowercaseHexCharacters(string? id, bool valid)
        => Assert.Equal(valid, JobValidation.IsId(id));

    [Theory]
    [InlineData("a", true)]
    [InlineData("order-10231:attempt~1!", true)]
    [InlineData("", false)]
    [InlineData("two words", false)]
    [InlineData("tab\there", false)]
    [InlineData("caf\u00e9", false)]
    [InlineData("delete\u007f", false)]
    [InlineData(null, false)]
    public void IdempotencyKeysAreVisibleAscii(string? key, bool valid)
        => Assert.Equal(valid, JobValidation.IsIdempotencyKey(key));

    [Fact]
    public void IdempotencyKeysHoldAtMostOneHundredTwentyEightCharacters()
    {
        Assert.True(JobValidation.IsIdempotencyKey(new string('k', 128)));
        Assert.False(JobValidation.IsIdempotencyKey(new string('k', 129)));
    }

    [Fact]
    public void JobDocumentUsesTheDocumentedPropertyNames()
    {
        static string[] Names(JsonElement element) => element.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();
        var time = new DateTimeOffset(2026, 11, 2, 3, 10, 0, TimeSpan.Zero);
        var finished = new RenderJob
        {
            Id = "9f1c2e4d6b7a4c3e8d5f0a1b2c3d4e5f", Status = JobStatus.Failed, CreatedUtc = time, StartedUtc = time, CompletedUtc = time, ExpiresUtc = time,
            QueuePosition = 1, PageCount = 2, DurationMs = 3, FileName = "statement.pdf", Printer = "office",
            PrintJob = new("receipt", "office", "submitted", 2), Error = new(504, "Render deadline expired", "Check the print queue.", "deadline", false),
            Links = new("/v1/jobs/9f1c2e4d6b7a4c3e8d5f0a1b2c3d4e5f", "/v1/jobs/9f1c2e4d6b7a4c3e8d5f0a1b2c3d4e5f/result")
        };
        using var full = JsonDocument.Parse(JsonSerializer.Serialize(finished, JsonDefaults.Options));
        Assert.Equal(new[] { "completedUtc", "createdUtc", "durationMs", "error", "expiresUtc", "fileName", "id", "links", "pageCount", "printJob", "printer", "queuePosition", "startedUtc", "status" },
            Names(full.RootElement));
        Assert.Equal(new[] { "code", "detail", "retryable", "status", "title", "type" }, Names(full.RootElement.GetProperty("error")));
        Assert.Equal(new[] { "jobId", "pageCount", "printer", "status" }, Names(full.RootElement.GetProperty("printJob")));
        Assert.Equal(new[] { "result", "self" }, Names(full.RootElement.GetProperty("links")));
        // Members that do not apply yet are left out, and the computed IsTerminal is never written.
        using var queued = JsonDocument.Parse(JsonSerializer.Serialize(new RenderJob { Id = finished.Id, CreatedUtc = time, ExpiresUtc = time, QueuePosition = 12 }, JsonDefaults.Options));
        Assert.Equal(new[] { "createdUtc", "expiresUtc", "fileName", "id", "queuePosition", "status" }, Names(queued.RootElement));
    }

    [Fact]
    public void DocumentedJobDocumentsAreReadByTheContract()
    {
        var queued = JsonSerializer.Deserialize<RenderJob>("""
            {
              "id": "9f1c2e4d6b7a4c3e8d5f0a1b2c3d4e5f",
              "status": "queued",
              "queuePosition": 12,
              "createdUtc": "2026-11-02T03:10:00Z",
              "expiresUtc": "2026-11-02T03:20:00Z",
              "fileName": "statement-10231.pdf",
              "links": { "self": "/v1/jobs/9f1c2e4d6b7a4c3e8d5f0a1b2c3d4e5f", "result": "/v1/jobs/9f1c2e4d6b7a4c3e8d5f0a1b2c3d4e5f/result" }
            }
            """, JsonDefaults.Options)!;
        Assert.Equal(JobStatus.Queued, queued.Status);
        Assert.False(queued.IsTerminal);
        Assert.Equal(12, queued.QueuePosition);
        Assert.Equal(TimeSpan.FromMinutes(10), queued.ExpiresUtc - queued.CreatedUtc);
        Assert.Equal("/v1/jobs/9f1c2e4d6b7a4c3e8d5f0a1b2c3d4e5f/result", queued.Links!.Result);

        var failed = JsonSerializer.Deserialize<RenderJob>("""
            {
              "id": "9f1c2e4d6b7a4c3e8d5f0a1b2c3d4e5f",
              "status": "failed",
              "createdUtc": "2026-11-02T03:10:00Z",
              "startedUtc": "2026-11-02T03:10:01Z",
              "completedUtc": "2026-11-02T03:10:31Z",
              "expiresUtc": "2026-11-02T04:10:31Z",
              "fileName": "statement-10231.pdf",
              "printer": "office",
              "error": { "type": "about:blank", "title": "Render deadline expired", "status": 504, "detail": "Check the print queue before resubmitting.", "code": "deadline", "retryable": false }
            }
            """, JsonDefaults.Options)!;
        Assert.True(failed.IsTerminal);
        Assert.Equal(504, failed.Error!.Status);
        Assert.Equal("deadline", failed.Error.Code);
        Assert.False(failed.Error.Retryable);
        Assert.Equal("office", failed.Printer);
    }
}
