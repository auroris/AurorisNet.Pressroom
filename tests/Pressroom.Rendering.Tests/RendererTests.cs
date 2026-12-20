using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using Pressroom.Contracts;
using Pressroom.Rendering;
using UglyToad.PdfPig;
using Xunit;

[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]

namespace Pressroom.Rendering.Tests;

public sealed class RendererUnitTests
{
    [Theory]
    [InlineData("<!doctype html><html><head><BASE href='https://example.com'></head></html>", true)]
    [InlineData("<!-- <base href='https://example.com'> --><p>Static</p>", false)]
    [InlineData("<script>const x = '<base href=\"https://example.com\">';</script>", false)]
    [InlineData("<head><base\nhref='https://example.com'></head>", true)]
    [InlineData("<noscript><base href='https://example.com'></noscript>", true)]
    public void BaseValidationParsesHtmlInsteadOfMatchingText(string html, bool expected)
        => Assert.Equal(expected, DocumentValidator.HasBaseElement(html));

    [Fact]
    public void PdfOptionsKeepDefaultsAndCustomPaperDimensions()
    {
        var defaults = BrowserRenderer.MapPdfOptions(new RenderOptions());
        Assert.Equal("Letter", defaults.Format);
        Assert.True(defaults.Tagged);
        Assert.True(defaults.Outline);
        Assert.Null(defaults.Path);
        var custom = BrowserRenderer.MapPdfOptions(new RenderOptions
        {
            PageSize = PageSize.Custom("4in", "6in"),
            PreferCssPageSize = true,
            Margins = new() { Top = "5mm", Bottom = "5mm", Left = "5mm", Right = "5mm" }
        });
        Assert.Null(custom.Format);
        Assert.Equal("4in", custom.Width);
        Assert.Equal("6in", custom.Height);
        Assert.True(custom.PreferCSSPageSize);
        Assert.Equal("5mm", custom.Margin?.Top);
    }

    [Fact]
    public void PrintTemplatesArePrefixedWithTheResourcePolicyAndOtherOptionsAreCarriedOver()
    {
        var mapped = BrowserRenderer.MapPdfOptions(new RenderOptions
        {
            HeaderTemplate = "<span class=\"title\"></span>", FooterTemplate = null,
            Landscape = true, Scale = 0.5, PrintBackground = false, DisplayHeaderFooter = false, Tagged = false, Outline = false
        }, "A4");
        // Chromium prints the templates as documents of their own, so each must carry the policy first.
        Assert.StartsWith("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src data:;", mapped.HeaderTemplate);
        Assert.Contains("script-src 'none'", mapped.HeaderTemplate);
        Assert.EndsWith("\"><span class=\"title\"></span>", mapped.HeaderTemplate);
        Assert.Null(mapped.FooterTemplate);
        Assert.StartsWith("<meta http-equiv=\"Content-Security-Policy\"", BrowserRenderer.MapPdfOptions(new RenderOptions()).FooterTemplate);
        Assert.Equal("A4", mapped.Format);
        Assert.True(mapped.Landscape);
        Assert.Equal(0.5f, mapped.Scale);
        Assert.False(mapped.PrintBackground);
        Assert.False(mapped.DisplayHeaderFooter);
        Assert.False(mapped.Tagged);
        Assert.False(mapped.Outline);
    }

    [Fact]
    public void InvalidSettingsFailBeforeBrowserStartup()
    {
        Assert.Throws<InvalidOperationException>(() => new RenderSettings { Concurrency = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new RenderSettings { DefaultTimeoutMs = 60_000, MaxTimeoutMs = 30_000 }.Validate());
    }

    [Fact]
    public async Task DisabledJavaScriptCannotBeBypassedWithALocalReadinessExpression()
    {
        using var renderer = new BrowserRenderer(Options.Create(new RenderSettings()),
            Options.Create(new PathsSettings()), Options.Create(new FontsSettings()),
            NullLogger<BrowserRenderer>.Instance);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => renderer.RenderAsync(new()
        {
            Html = "<p>Static document</p>",
            Options = new() { JavaScript = false, Readiness = new() { Function = "window.executed = true" } }
        }, TestContext.Current.CancellationToken));
        Assert.Contains("requires JavaScript", error.Message);
        Assert.Equal(0, renderer.GetSnapshot().Active);
        Assert.Equal(0, renderer.GetSnapshot().Queued);
    }

    [Fact]
    public async Task RequestsOutsideTheRendererContractAreRejected()
    {
        using var renderer = Renderer();
        foreach (var options in new[] { null, new RenderOptions { TimeoutMs = 0 }, new RenderOptions { TimeoutMs = 60_001 } })
            await Assert.ThrowsAsync<ArgumentException>(() => renderer.RenderAsync(new() { Html = "<p>Static document</p>", Options = options }, TestContext.Current.CancellationToken));
        Assert.Equal(0, renderer.GetSnapshot().Queued);
    }

    [Fact]
    public async Task RenderBeforeStartIsUnavailableAndLeavesNoQueuedWork()
    {
        using var renderer = Renderer(new RenderSettings { Concurrency = 1 });
        // The second call needs the one slot back; the short budget bounds the wait if it was not returned.
        for (var attempt = 0; attempt < 2; attempt++)
            await Assert.ThrowsAsync<RenderUnavailableException>(() => renderer.RenderAsync(new()
            {
                Html = "<p>Too early</p>", Options = new() { TimeoutMs = 2000 }
            }, TestContext.Current.CancellationToken));
        var snapshot = renderer.GetSnapshot();
        Assert.False(snapshot.IsReady);
        Assert.Equal(0, snapshot.Active);
        Assert.Equal(0, snapshot.Queued);
    }

    [Fact]
    public async Task FailedStartRemovesItsInstanceFolderAndCannotBeRepeated()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64) Assert.Skip("The browser package supports x64 processes only.");
        var stateRoot = Path.Combine(Path.GetTempPath(), "pressroom-renderer-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using var renderer = Renderer(new RenderSettings { BrowsersPath = "no-browsers-" + Guid.NewGuid().ToString("N") }, stateRoot);
            var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.StartAsync(TestContext.Current.CancellationToken));
            Assert.Contains("browsers directory", missing.Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(stateRoot, "temp")));
            Assert.False(renderer.GetSnapshot().IsReady);
            var repeated = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.StartAsync(TestContext.Current.CancellationToken));
            Assert.Contains("only once", repeated.Message);
            await Assert.ThrowsAsync<RenderUnavailableException>(() => renderer.RenderAsync(new() { Html = "<p>Static document</p>" }, TestContext.Current.CancellationToken));
        }
        finally
        {
            if (Directory.Exists(stateRoot)) Directory.Delete(stateRoot, recursive: true);
        }
    }

    [Fact]
    public async Task StateRootInsideTheReleaseFolderIsRefusedBeforeAnythingIsWritten()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64) Assert.Skip("The browser package supports x64 processes only.");
        var stateRoot = Path.Combine(AppContext.BaseDirectory, "state-" + Guid.NewGuid().ToString("N"));
        using var renderer = Renderer(stateRoot: stateRoot);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.StartAsync(TestContext.Current.CancellationToken));
        Assert.Contains("StateRoot", error.Message);
        Assert.False(Directory.Exists(stateRoot));
    }

    [Fact]
    public void PackagedFontManifestMatchesItsFiles()
    {
        // The catalog checks every file against its checksum; a font updated without its hash fails here.
        var catalog = new FontCatalog(RuntimePaths.ResolveApplicationPath(new FontsSettings().Manifest));
        Assert.Contains(new PackagedFont("Noto Sans", "400", "normal"), catalog.Fonts);
        Assert.Equal(catalog.Fonts.Count, catalog.Css.Split("@font-face{").Length - 1);
    }

    [Theory]
    [InlineData("family", "x';}body{")]
    [InlineData("weight", "bold")]
    // A pattern that ends in $ would accept a final line feed, which would then reach the style sheet.
    [InlineData("family", "Noto Sans\n")]
    [InlineData("weight", "400\n")]
    [InlineData("style", "oblique")]
    [InlineData("file", "../NotoSans-Regular.ttf")]
    [InlineData("sha256", "0000000000000000000000000000000000000000000000000000000000000000")]
    public void FontManifestRejectsUnsafeOrMismatchedEntries(string property, string value)
    {
        var directory = Path.Combine(Path.GetTempPath(), "pressroom-font-tests", Guid.NewGuid().ToString("N"));
        var fonts = Path.Combine(directory, "fonts");
        Directory.CreateDirectory(fonts);
        try
        {
            var packaged = RuntimePaths.ResolveApplicationPath("fonts/NotoSans-Regular.ttf");
            File.Copy(packaged, Path.Combine(fonts, "NotoSans-Regular.ttf"));
            // The file outside the manifest folder exists, so only the path check can refuse it.
            File.Copy(packaged, Path.Combine(directory, "NotoSans-Regular.ttf"));
            var face = new Dictionary<string, string>
            {
                ["family"] = "Noto Sans", ["weight"] = "400", ["style"] = "normal", ["file"] = "NotoSans-Regular.ttf",
                ["sha256"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(packaged)))
            };
            var manifest = Path.Combine(fonts, "manifest.json");
            File.WriteAllText(manifest, JsonSerializer.Serialize(new { fonts = new[] { face } }));
            Assert.Single(new FontCatalog(manifest).Fonts);
            face[property] = value;
            File.WriteAllText(manifest, JsonSerializer.Serialize(new { fonts = new[] { face } }));
            Assert.Throws<InvalidOperationException>(() => new FontCatalog(manifest));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void MissingOrEmptyFontManifestStopsStartup()
    {
        var directory = Path.Combine(Path.GetTempPath(), "pressroom-font-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var manifest = Path.Combine(directory, "manifest.json");
            Assert.Throws<InvalidOperationException>(() => new FontCatalog(manifest));
            foreach (var content in new[] { "null", "{}", "{\"fonts\":[]}" })
            {
                File.WriteAllText(manifest, content);
                Assert.Throws<InvalidOperationException>(() => new FontCatalog(manifest));
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static BrowserRenderer Renderer(RenderSettings? settings = null, string? stateRoot = null) => new(
        Options.Create(settings ?? new RenderSettings()),
        Options.Create(stateRoot is null ? new PathsSettings() : new PathsSettings { StateRoot = stateRoot }),
        Options.Create(new FontsSettings()), NullLogger<BrowserRenderer>.Instance);
}

public sealed class BrowserFactAttribute : FactAttribute
{
    public BrowserFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = 0)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (!BrowserFixture.Enabled)
            Skip = "Set PRESSROOM_RUN_BROWSER_TESTS=1 after installing the matching browser to run real Chromium tests.";
    }
}

public sealed class BrowserFixture : IAsyncLifetime
{
    public static bool Enabled => Environment.GetEnvironmentVariable("PRESSROOM_RUN_BROWSER_TESTS") == "1";
    public BrowserRenderer Renderer { get; private set; } = null!;
    private string _stateRoot = "";
    private readonly Dictionary<string, string?> _originalEnvironment = [];

    public async ValueTask InitializeAsync()
    {
        if (!Enabled) return;
        foreach (var name in new[] { "TEMP", "TMP", "TMPDIR", "PLAYWRIGHT_BROWSERS_PATH", "PLAYWRIGHT_NODEJS_PATH" })
            _originalEnvironment[name] = Environment.GetEnvironmentVariable(name);
        _stateRoot = Path.Combine(Path.GetTempPath(), "pressroom-integration", Guid.NewGuid().ToString("N"));
        Renderer = new(
            Options.Create(new RenderSettings
            {
                BrowsersPath = Environment.GetEnvironmentVariable("PRESSROOM_TEST_BROWSERS_PATH") ?? "browsers",
                ChromiumPath = Environment.GetEnvironmentVariable("PRESSROOM_TEST_CHROMIUM_PATH"),
                ChromiumSandbox = Environment.GetEnvironmentVariable("PRESSROOM_TEST_SANDBOX") != "false",
                RestartAfterRenders = 5,
                Concurrency = 2
            }),
            Options.Create(new PathsSettings { StateRoot = _stateRoot }),
            Options.Create(new FontsSettings()),
            NullLogger<BrowserRenderer>.Instance);
        await Renderer.StartAsync(CancellationToken.None);
    }

    public async Task ReadyAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!Renderer.GetSnapshot().IsReady) await Task.Delay(25, timeout.Token);
    }

    public async Task<RenderOutput> RenderAsync(string html, RenderOptions? options = null, CancellationToken cancellation = default)
    {
        await ReadyAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        return await Renderer.RenderAsync(new() { Html = html, Options = options ?? new() }, deadline.Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (!Enabled) return;
        await Renderer.StopAsync(CancellationToken.None);
        Renderer.Dispose();
        foreach (var pair in _originalEnvironment) Assert.Equal(pair.Value, Environment.GetEnvironmentVariable(pair.Key));
        if (Directory.Exists(_stateRoot)) Directory.Delete(_stateRoot, true);
    }
}

public sealed class BrowserIntegrationTests(BrowserFixture fixture) : IClassFixture<BrowserFixture>
{
    [BrowserFact]
    public async Task SandboxCapabilityCheckRejectsADocumentWithoutEnforcedConnectionPolicy()
    {
        await fixture.ReadyAsync();
        var browser = fixture.Renderer.CurrentBrowser!;
        await using var context = await browser.NewContextAsync(new() { Offline = true });
        var page = await context.NewPageAsync();
        // Simulate an older/overridden browser ignoring the header. The probe only
        // constructs an RTC object; it never gathers candidates or contacts a server.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => BrowserRenderer.VerifySandboxAsync(page, CancellationToken.None));
        Assert.Contains("network sandbox", error.Message);
    }

    [BrowserFact]
    public async Task StaticBilingualDocumentHasEmbeddedFontTwoLetterPagesTagsOutlineAndPageNumbers()
    {
        var result = await fixture.RenderAsync("""
            <!doctype html><html lang="fr"><head><meta charset="utf-8"><title>Ordres / Orders</title>
            <style>body { font-family:'Noto Sans', sans-serif; } .page { break-before:page; }</style></head>
            <body><h1>Orders / Ordres</h1><p>École. Québec. Français. Œuvre.</p>
            <img width="20" height="20" src="data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='20' height='20'%3E%3Crect width='20' height='20' fill='red'/%3E%3C/svg%3E">
            <section class="page"><h2>Deuxième page</h2><p>Prêt à imprimer.</p></section></body></html>
            """);
        Assert.Equal(2, result.PageCount);
        Assert.Equal(0, result.BlockedResources);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.Equal(612, pdf.GetPage(1).Width, precision: 0);
        Assert.Equal(792, pdf.GetPage(1).Height, precision: 0);
        var text = string.Join(" ", pdf.GetPages().Select(p => p.Text));
        Assert.Contains("Québec", text);
        Assert.DoesNotContain("Ordres / Orders", text);
        Assert.Contains("Page 1 / 2", text);
        Assert.Contains("Page 2 / 2", text);
        Assert.Contains(pdf.GetPage(1).Letters, letter => letter.FontName?.Contains("NotoSans", StringComparison.Ordinal) == true);
        var syntax = Encoding.Latin1.GetString(result.Pdf);
        Assert.Contains("/StructTreeRoot", syntax);
        Assert.Contains("/Outlines", syntax);
    }

    [BrowserFact]
    public async Task PrintAndScreenMediaSelectDifferentContentAndCustomPaperWorks()
    {
        const string html = "<style>.screen{display:none}@media screen{.screen{display:block}.print{display:none}}</style><p class='print'>PRINT_MARKER</p><p class='screen'>SCREEN_MARKER</p>";
        var options = new RenderOptions
        {
            PageSize = PageSize.Custom("4in", "6in"), DisplayHeaderFooter = false,
            Margins = new() { Top = "5mm", Bottom = "5mm", Left = "5mm", Right = "5mm" }
        };
        using var print = PdfDocument.Open((await fixture.RenderAsync(html, options)).Pdf);
        using var screen = PdfDocument.Open((await fixture.RenderAsync(html, options with { Media = "screen" })).Pdf);
        Assert.Contains("PRINT_MARKER", print.GetPage(1).Text);
        Assert.DoesNotContain("SCREEN_MARKER", print.GetPage(1).Text);
        Assert.Contains("SCREEN_MARKER", screen.GetPage(1).Text);
        Assert.Equal(288, screen.GetPage(1).Width, precision: 0);
        Assert.Equal(432, screen.GetPage(1).Height, precision: 0);
    }


    [BrowserFact]
    public async Task ReadinessFailureIsBoundedAndNextRenderSucceeds()
    {
        var elapsed = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<RenderDocumentException>(() => fixture.RenderAsync("<p>Never ready</p>", new()
        {
            JavaScript = true,
            Readiness = new() { Function = "false", TimeoutMs = 150 }
        }));
        Assert.Contains("readiness", error.Message);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Equal(0, fixture.Renderer.GetSnapshot().Active);
        Assert.Equal(1, (await fixture.RenderAsync("<p>Recovered</p>")).PageCount);
    }

    [BrowserFact]
    public async Task MissingReadinessSelectorFailsWithinItsBudgetAndNextRenderSucceeds()
    {
        var error = await Assert.ThrowsAsync<RenderDocumentException>(() => fixture.RenderAsync("<p>No such element</p>", new()
        {
            Readiness = new() { Selector = "#never", TimeoutMs = 150 }
        }));
        Assert.Contains("readiness", error.Message);
        Assert.Equal(0, fixture.Renderer.GetSnapshot().Active);
        Assert.Equal(1, (await fixture.RenderAsync("<p id=\"ready\">Present</p>", new() { Readiness = new() { Selector = "#ready" } })).PageCount);
    }

    [BrowserFact]
    public async Task OwnProcessingBudgetEndsARenderWithoutACallerToken()
    {
        await fixture.ReadyAsync();
        var elapsed = Stopwatch.StartNew();
        // No caller token and a readiness budget far beyond the processing budget: only the
        // renderer's own bound can end this render.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Renderer.RenderAsync(new()
        {
            Html = "<p>Never ready</p>",
            Options = new() { JavaScript = true, TimeoutMs = 300, Readiness = new() { Function = "false", TimeoutMs = 30_000 } }
        }, CancellationToken.None));
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(15));
        Assert.Equal(0, fixture.Renderer.GetSnapshot().Active);
        Assert.Equal(1, (await fixture.RenderAsync("<p>Recovered</p>")).PageCount);
    }

    [BrowserFact]
    public async Task LocaleAndTimeZoneReachTheDocument()
    {
        var result = await fixture.RenderAsync("""
            <!doctype html><html><body><p id="out"></p><script>
            document.getElementById('out').textContent = 'LOCALE=' + navigator.language
                + ' ZONE=' + Intl.DateTimeFormat().resolvedOptions().timeZone
                + ' NOON=' + new Date(Date.UTC(2026, 0, 15, 12)).toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit' });
            </script></body></html>
            """, new() { JavaScript = true, DisplayHeaderFooter = false, Locale = "fr-CA", TimeZone = "America/St_Johns" });
        using var pdf = PdfDocument.Open(result.Pdf);
        var text = pdf.GetPage(1).Text;
        Assert.Contains("LOCALE=fr-CA", text);
        Assert.Contains("ZONE=America/St_Johns", text);
        // Noon UTC in January is 08:30 in Newfoundland.
        Assert.Contains("NOON=08:30", text);
    }

    [BrowserFact]
    public async Task CancellationClosesContextBeforeReusingCapacity()
    {
        await fixture.ReadyAsync();
        using var cancellation = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.RenderAsync("<p>Waiting</p>", new()
        {
            JavaScript = true,
            Readiness = new() { Function = "false", TimeoutMs = 10_000 }
        }, cancellation.Token));
        Assert.Equal(0, fixture.Renderer.GetSnapshot().Active);
        var result = await fixture.RenderAsync("<p>Capacity released</p>");
        Assert.Equal(1, result.PageCount);
    }

    [BrowserFact]
    public async Task NetworkLocalFileWebSocketFramePopupAndCssRequestsCannotReachListener()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var result = await fixture.RenderAsync($$"""
            <html><head><style>@import url('http://127.0.0.1:{{port}}/css');</style></head><body>
            <img src="http://127.0.0.1:{{port}}/image"><iframe src="http://127.0.0.1:{{port}}/frame"></iframe>
            <img src="file:///etc/passwd"><p>Network isolation</p><script>
            fetch('http://127.0.0.1:{{port}}/fetch').catch(() => {});
            window.open('http://127.0.0.1:{{port}}/popup');
            const ws = new WebSocket('ws://127.0.0.1:{{port}}/socket'); ws.onerror = () => {};
            try { if (navigator.serviceWorker) navigator.serviceWorker.register('http://127.0.0.1:{{port}}/worker.js').catch(() => {}); } catch {}
            </script></body></html>
            """, new() { JavaScript = true, Readiness = new() { DelayMs = 300 } });
        Assert.True(result.BlockedResources >= 5);
        Assert.False(listener.Pending());
        Assert.Equal(1, result.PageCount);
    }

    [BrowserFact]
    public async Task ScriptErrorsReturnOnlyContentFreeDiagnostics()
    {
        var error = await Assert.ThrowsAsync<RenderDocumentException>(() => fixture.RenderAsync("<script>throw new Error('SECRET_DOCUMENT_VALUE')</script>", new() { JavaScript = true }));
        Assert.DoesNotContain("SECRET_DOCUMENT_VALUE", error.ToString());
        Assert.Contains("JavaScript", error.Message);
    }

    [BrowserFact]
    public async Task PlannedRecycleDrainsConcurrentRendersAndReturnsReady()
    {
        await fixture.ReadyAsync();
        var previousRestart = fixture.Renderer.GetSnapshot().LastRestartUtc;
        for (var batch = 0; batch < 3; batch++)
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(i => fixture.RenderAsync($"<h1>Concurrent {batch}-{i}</h1>",
                new() { Readiness = new() { DelayMs = 100 } })));
            Assert.All(results, result => Assert.Equal(1, result.PageCount));
            await fixture.ReadyAsync();
        }
        var snapshot = fixture.Renderer.GetSnapshot();
        Assert.True(snapshot.LastRestartUtc > previousRestart);
        Assert.Equal(0, snapshot.Active);
        Assert.Equal(0, snapshot.Queued);
    }

    [BrowserFact]
    public async Task BrowserCrashFailsActiveRenderAndSupervisorWarmsReplacement()
    {
        await fixture.ReadyAsync();
        var previousRestart = fixture.Renderer.GetSnapshot().LastRestartUtc;
        var rendering = fixture.RenderAsync("<p>Active during browser crash</p>", new()
        {
            JavaScript = true,
            Readiness = new() { Function = "false", TimeoutMs = 10_000 }
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (fixture.Renderer.GetSnapshot().Active == 0) await Task.Delay(10, deadline.Token);

        // Fault injection only: obtain this fixture's owned browser and crash it through
        // CDP. No production testing endpoint and no machine-wide process-name kill.
        var browser = fixture.Renderer.CurrentBrowser!;
        var cdp = await browser.NewBrowserCDPSessionAsync();
        await Assert.ThrowsAnyAsync<PlaywrightException>(() => cdp.SendAsync("Browser.crash"));
        await Assert.ThrowsAsync<RenderUnavailableException>(() => rendering);
        await fixture.ReadyAsync();
        Assert.True(fixture.Renderer.GetSnapshot().LastRestartUtc > previousRestart);
        Assert.Equal(1, (await fixture.RenderAsync("<p>Browser recovered</p>")).PageCount);
    }
}
