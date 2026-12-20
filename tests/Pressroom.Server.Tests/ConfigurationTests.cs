using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pressroom.Rendering;
using Pressroom.Server.Authentication;
using Pressroom.Server.Infrastructure;
using Pressroom.Server.Jobs;
using Pressroom.Server.Printing;
using Xunit;

namespace Pressroom.Server.Tests;

public sealed class ConfigurationTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "pressroom-configuration-tests", Guid.NewGuid().ToString("N"));

    public ConfigurationTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public void ApiKeyModeRequiresAtLeastOneConfiguredKey()
    {
        Assert.Equal(AuthMode.ApiKey, new AuthSettings().Mode);
        Assert.False(new ApiKeySettings().AllowJavaScript);
        Assert.Throws<InvalidOperationException>(() => ServerConfiguration.ValidateAuthSettings(new AuthSettings()));
        ServerConfiguration.ValidateAuthSettings(new AuthSettings
        {
            ApiKeys = new() { ["caller"] = new() { Secret = TestApplication.Secret } }
        });
    }

    [Fact]
    public void AnonymousModeMustBeExplicitAndDoesNotRequireKeys()
    {
        ServerConfiguration.ValidateAuthSettings(new AuthSettings { Mode = AuthMode.Anonymous });
        Assert.Throws<InvalidOperationException>(() => ServerConfiguration.ValidateAuthSettings(new AuthSettings { Mode = (AuthMode)123 }));
    }

    [Fact]
    public void DuplicateSecretsCannotHaveAmbiguousJavaScriptPermissions()
    {
        foreach (var mode in new[] { AuthMode.ApiKey, AuthMode.Anonymous })
        {
            var error = Assert.Throws<InvalidOperationException>(() => ServerConfiguration.ValidateAuthSettings(new AuthSettings
            {
                Mode = mode,
                ApiKeys = new()
                {
                    ["static"] = new() { Secret = TestApplication.Secret },
                    ["charts"] = new() { Secret = TestApplication.Secret, AllowJavaScript = true }
                }
            }));
            Assert.DoesNotContain(TestApplication.Secret, error.Message);
        }
    }

    [Fact]
    public void NullKeyObjectsFailValidation()
    {
        Assert.Throws<InvalidOperationException>(() => ServerConfiguration.ValidateAuthSettings(new AuthSettings
        {
            ApiKeys = new() { ["caller"] = null! }
        }));
    }

    [Theory]
    [InlineData("", "a-valid-length-secret")]
    [InlineData(" ", "a-valid-length-secret")]
    [InlineData("caller", "")]
    [InlineData("caller", "short")]
    [InlineData("caller", "                ")]
    public void InvalidConfiguredKeysFailValidationEvenInAnonymousMode(string identifier, string secret)
    {
        foreach (var mode in new[] { AuthMode.ApiKey, AuthMode.Anonymous })
            Assert.Throws<InvalidOperationException>(() => ServerConfiguration.ValidateAuthSettings(new AuthSettings
            {
                Mode = mode,
                ApiKeys = new() { [identifier] = new() { Secret = secret } }
            }));
    }

    [Theory]
    [InlineData(129, 32)]
    [InlineData(6, 4097)]
    public void OversizedConfiguredKeysFailValidation(int identifierLength, int secretLength)
    {
        Assert.Throws<InvalidOperationException>(() => ServerConfiguration.ValidateAuthSettings(new AuthSettings
        {
            ApiKeys = new() { [new string('i', identifierLength)] = new() { Secret = new string('s', secretLength) } }
        }));
    }

    [Fact]
    public void ExternalJsonOverridesDefaultsAndResolvesRelativeToApplicationDirectory()
    {
        WriteJson("appsettings.json", new
        {
            ConfigurationFile = "pressroom.settings.json",
            Auth = new { Mode = "ApiKey" },
            Render = new { Concurrency = 2, QueueLimit = 8 }
        });
        WriteJson("pressroom.settings.json", new
        {
            Auth = new
            {
                ApiKeys = new Dictionary<string, object>
                {
                    ["caller"] = new { Secret = TestApplication.Secret },
                    ["charts"] = new { Secret = TestApplication.StaticSecret, AllowJavaScript = true }
                }
            },
            Render = new { Concurrency = 3 }
        });
        using var configuration = new ConfigurationManager();
        ApplicationConfiguration.Configure(configuration, _directory);
        Assert.Equal("3", configuration["Render:Concurrency"]);
        Assert.Equal("8", configuration["Render:QueueLimit"]);
        var auth = configuration.GetSection("Auth").Get<AuthSettings>()!;
        Assert.Equal(AuthMode.ApiKey, auth.Mode);
        Assert.Equal(TestApplication.Secret, auth.ApiKeys["caller"].Secret);
        Assert.False(auth.ApiKeys["caller"].AllowJavaScript);
        Assert.True(auth.ApiKeys["charts"].AllowJavaScript);
        ServerConfiguration.ValidateAuthSettings(auth);
    }

    [Fact]
    public void PrintersBindFromAppsettingsAndExternalOverrides()
    {
        WriteJson("appsettings.json", new
        {
            Printing = new { SumatraPdfPath = Path.Combine(_directory, "SumatraPDF.exe"), Printers = new Dictionary<string, string> { ["office"] = "Old Printer" } }
        });
        WriteJson("selected.json", new
        {
            Printing = new { CupsCommandPath = "/usr/bin/lpr", Printers = new Dictionary<string, string> { ["office"] = "Office Printer", ["pdf-test"] = "Microsoft Print to PDF" } }
        });
        using var configuration = new ConfigurationManager();
        ApplicationConfiguration.Configure(configuration, _directory, "selected.json");
        var printing = configuration.GetSection("Printing").Get<PrintingSettings>()!;
        printing.Validate();
        Assert.Equal("/usr/bin/lpr", printing.CupsCommandPath);
        Assert.Equal("Office Printer", printing.Printers["office"]);
        Assert.Equal("Microsoft Print to PDF", printing.Printers["pdf-test"]);
        Assert.Equal(Path.Combine(_directory, "SumatraPDF.exe"), printing.SumatraPdfPath);
    }

    [Fact]
    public void ExplicitFileSelectionOverridesThePathInAppsettings()
    {
        WriteJson("appsettings.json", new { ConfigurationFile = "missing.json" });
        WriteJson("selected.json", new { Auth = new { Mode = "Anonymous" } });
        using var configuration = new ConfigurationManager();
        ApplicationConfiguration.Configure(configuration, _directory, "selected.json");
        Assert.Equal("Anonymous", configuration["Auth:Mode"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitlySelectedMissingFileFails(bool argumentSelection)
    {
        WriteJson("appsettings.json", new { ConfigurationFile = argumentSelection ? "" : "missing.json" });
        using var configuration = new ConfigurationManager();
        Assert.Throws<FileNotFoundException>(() => ApplicationConfiguration.Configure(configuration, _directory,
            argumentSelection ? "missing.json" : null));
    }

    [Fact]
    public void EnvironmentAndCommandLineProvidersCannotOverrideApplicationFiles()
    {
        const string variable = "PRESSROOM_CONFIGURATION_TEST_Auth__Mode";
        var original = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "Anonymous");
            WriteJson("appsettings.json", new { ConfigurationFile = "pressroom.settings.json", Auth = new { Mode = "ApiKey" } });
            WriteJson("pressroom.settings.json", new { Auth = new { ApiKeys = new Dictionary<string, object> { ["caller"] = new { Secret = TestApplication.Secret } } } });
            using var configuration = new ConfigurationManager();
            configuration.AddEnvironmentVariables("PRESSROOM_CONFIGURATION_TEST_");
            configuration.AddCommandLine(["--Auth:Mode", "Anonymous", "--Auth:ApiKeys:injected:Secret", "an-unwanted-command-line-secret"]);
            Assert.Equal("Anonymous", configuration["Auth:Mode"]);
            ApplicationConfiguration.Configure(configuration, _directory);
            Assert.Equal("ApiKey", configuration["Auth:Mode"]);
            Assert.Null(configuration["Auth:ApiKeys:injected:Secret"]);
            Assert.Equal(TestApplication.Secret, configuration["Auth:ApiKeys:caller:Secret"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, original);
        }
    }

    [Theory]
    [InlineData("Render", "Concurency")]
    [InlineData("Paths", "StateRot")]
    [InlineData("Fonts", "Manifests")]
    [InlineData("Auth", "WindowsEnabled")]
    [InlineData("Printing", "Printer")]
    [InlineData("Jobs", "Worker")]
    public void MisspeltKeysFailBindingInEverySettingsSection(string section, string key)
    {
        using var services = BindSettings(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [$"{section}:{key}"] = "1" }).Build());
        var error = Assert.Throws<InvalidOperationException>(() => Bind(services, section));
        Assert.Contains(key, error.Message);
    }

    [Theory]
    [InlineData("src/Pressroom.Server/appsettings.json")]
    [InlineData("samples/pressroom.settings.example.json")]
    [InlineData("deploy/check.settings.json")]
    public void ShippedSettingsFilesUseOnlyKnownKeys(string relativePath)
    {
        using var services = BindSettings(new ConfigurationBuilder().AddJsonFile(Path.Combine(TestHost.RepositoryRoot(), relativePath)).Build());
        foreach (var section in new[] { "Render", "Paths", "Fonts", "Auth", "Printing", "Jobs" })
            Assert.NotNull(Bind(services, section));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PackagedDefaultsPassStartupValidationAlsoWithJobsEnabled(bool jobsEnabled)
    {
        using var services = BindSettings(new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(TestHost.RepositoryRoot(), "src/Pressroom.Server/appsettings.json"))
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Jobs:Enabled"] = jobsEnabled.ToString() }).Build());
        var render = (RenderSettings)Bind(services, "Render");
        ServerConfiguration.ValidateRenderSettings(render);
        ((PrintingSettings)Bind(services, "Printing")).Validate();
        var jobs = (JobsSettings)Bind(services, "Jobs");
        Assert.Equal(jobsEnabled, jobs.Enabled);
        jobs.Validate(render);
    }

    [Fact]
    public void RenderSettingsOutsideTheirLimitsFailValidation()
    {
        ServerConfiguration.ValidateRenderSettings(new RenderSettings());
        ServerConfiguration.ValidateRenderSettings(new RenderSettings
        {
            Concurrency = 64, QueueLimit = 1024, MaxBodyBytes = ServerConfiguration.OuterBodyLimit - 1, DefaultTimeoutMs = 100,
            MaxTimeoutMs = 300_000, ShutdownTimeoutMs = 50_000, CleanupTimeoutMs = 100, RestartAfterRenders = 1
        });
        var invalid = new Dictionary<string, Action<RenderSettings>>
        {
            ["Concurrency above 64"] = settings => settings.Concurrency = 65,
            ["QueueLimit below 0"] = settings => settings.QueueLimit = -1,
            ["QueueLimit above 1024"] = settings => settings.QueueLimit = 1025,
            ["MaxBodyBytes of 0"] = settings => settings.MaxBodyBytes = 0,
            ["MaxBodyBytes at the host's limit"] = settings => settings.MaxBodyBytes = ServerConfiguration.OuterBodyLimit,
            ["DefaultTimeoutMs below 100"] = settings => settings.DefaultTimeoutMs = 99,
            ["MaxTimeoutMs above five minutes"] = settings => settings.MaxTimeoutMs = 300_001,
            ["ShutdownTimeoutMs below one second"] = settings => settings.ShutdownTimeoutMs = 999,
            ["ShutdownTimeoutMs above 50 seconds"] = settings => settings.ShutdownTimeoutMs = 50_001,
            ["CleanupTimeoutMs below 100"] = settings => settings.CleanupTimeoutMs = 99,
            ["CleanupTimeoutMs of half the shutdown time"] = settings => settings.CleanupTimeoutMs = settings.ShutdownTimeoutMs / 2,
            ["RestartAfterRenders of 0"] = settings => settings.RestartAfterRenders = 0,
            ["DefaultPageSize in another letter case"] = settings => settings.DefaultPageSize = "letter",
            ["DefaultPageSize that is not offered"] = settings => settings.DefaultPageSize = "B5",
            ["BrowsersPath that is blank"] = settings => settings.BrowsersPath = " "
        };
        Assert.All(invalid, change =>
        {
            var settings = new RenderSettings();
            change.Value(settings);
            Assert.Throws<InvalidOperationException>(() => ServerConfiguration.ValidateRenderSettings(settings));
        });
    }

    [Fact]
    public void JobSettingsOutsideTheirLimitsFailValidation()
    {
        var render = new RenderSettings { Concurrency = 4 };
        new JobsSettings { Enabled = true }.Validate(render);
        new JobsSettings { Enabled = true, Workers = 3, MaxQueuedPerKey = 200, MaxStoredBytes = 1024 * 1024 }.Validate(render);
        var invalid = new Dictionary<string, Action<JobsSettings>>
        {
            ["Workers of 0"] = settings => settings.Workers = 0,
            ["Workers above 64"] = settings => settings.Workers = 65,
            ["Workers that leave no reserved slot"] = settings => settings.Workers = 4,
            ["ReservedSyncSlots of 0"] = settings => settings.ReservedSyncSlots = 0,
            ["ReservedSyncSlots of the whole concurrency"] = settings => settings.ReservedSyncSlots = 4,
            ["MaxQueued of 0"] = settings => settings.MaxQueued = 0,
            ["MaxQueued above 100000"] = settings => settings.MaxQueued = 100_001,
            ["MaxQueuedPerKey of 0"] = settings => settings.MaxQueuedPerKey = 0,
            ["MaxQueuedPerKey above MaxQueued"] = settings => settings.MaxQueuedPerKey = settings.MaxQueued + 1,
            ["MaxStoredBytes below 1 MiB"] = settings => settings.MaxStoredBytes = 1024 * 1024 - 1,
            ["MaxStoredBytes above 1 TiB"] = settings => settings.MaxStoredBytes = 1024L * 1024 * 1024 * 1024 + 1,
            ["MaxDownloadDuration below one second"] = settings => settings.MaxDownloadDuration = TimeSpan.FromMilliseconds(999),
            ["MaxDownloadDuration above one day"] = settings => settings.MaxDownloadDuration = TimeSpan.FromDays(1) + TimeSpan.FromSeconds(1),
            ["MaxQueueAge below one second"] = settings => settings.MaxQueueAge = TimeSpan.FromMilliseconds(999),
            ["ResultRetention above 30 days"] = settings => settings.ResultRetention = TimeSpan.FromDays(30) + TimeSpan.FromSeconds(1),
            ["RequestRetention of zero"] = settings => settings.RequestRetention = TimeSpan.Zero
        };
        Assert.All(invalid, change =>
        {
            var settings = new JobsSettings { Enabled = true };
            change.Value(settings);
            Assert.Throws<InvalidOperationException>(() => settings.Validate(render));
        });
    }

    [Fact]
    public void DisabledJobsDoNotConstrainRenderConcurrency()
    {
        // The packaged settings keep jobs off, and a server with one render slot must still start.
        var render = new RenderSettings { Concurrency = 1 };
        new JobsSettings().Validate(render);
        Assert.Throws<InvalidOperationException>(() => new JobsSettings { Enabled = true }.Validate(render));
    }

    [Fact]
    public void StateRootMustBeAbsoluteAndOutsideTheReleaseFolder()
    {
        foreach (var rejected in new[] { "", "state", AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "state") })
            Assert.Throws<InvalidOperationException>(() => ServerConfiguration.ResolveStateRoot(new PathsSettings { StateRoot = rejected }));
        Assert.Equal(Path.GetFullPath(_directory), ServerConfiguration.ResolveStateRoot(new PathsSettings { StateRoot = _directory }));
        // A folder beside the release folder whose name only starts the same way is not inside it.
        var sibling = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar) + "-state";
        Assert.Equal(sibling, ServerConfiguration.ResolveStateRoot(new PathsSettings { StateRoot = sibling }));
    }

    [Theory]
    [InlineData("--config")]
    [InlineData("--config", "--urls")]
    [InlineData("--config=")]
    [InlineData("--config", "first.json", "--config=second.json")]
    public async Task MalformedConfigSelectionStopsStartupWithoutFallingBackToAnotherFile(params string[] args)
    {
        var original = Console.Error;
        using var captured = new StringWriter();
        Console.SetError(captured);
        try { Assert.Equal(1, await Program.Main(args)); }
        finally { Console.SetError(original); }
        Assert.Contains("--config", captured.ToString());
    }

    private static ServiceProvider BindSettings(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        ApplicationConfiguration.AddSettings(services);
        return services.BuildServiceProvider();
    }

    private static object Bind(IServiceProvider services, string section) => section switch
    {
        "Render" => services.GetRequiredService<IOptions<RenderSettings>>().Value,
        "Paths" => services.GetRequiredService<IOptions<PathsSettings>>().Value,
        "Fonts" => services.GetRequiredService<IOptions<FontsSettings>>().Value,
        "Auth" => services.GetRequiredService<IOptions<AuthSettings>>().Value,
        "Printing" => services.GetRequiredService<IOptions<PrintingSettings>>().Value,
        "Jobs" => services.GetRequiredService<IOptions<JobsSettings>>().Value,
        _ => throw new ArgumentOutOfRangeException(nameof(section))
    };

    private void WriteJson(string name, object value) =>
        File.WriteAllText(Path.Combine(_directory, name), JsonSerializer.Serialize(value));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
