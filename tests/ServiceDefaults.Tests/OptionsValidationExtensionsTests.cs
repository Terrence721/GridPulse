using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace GridPulse.ServiceDefaults.Tests;

/// <summary>
/// AddValidatedOptions wires Configure + ValidateDataAnnotations + ValidateOnStart. The two public
/// Try* helpers exist so a service can report its own configuration failure and exit with a readable
/// message instead of an unhandled OptionsValidationException, so both the success and the failure
/// path of each is pinned here - including the failure text the helper writes to the console.
/// </summary>
public sealed class OptionsValidationExtensionsTests
{
    private const string SectionName = "ProbeOptions";

    [Fact]
    public void AddValidatedOptions_ValidConfiguration_ResolvesOptions()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.Configuration[$"{SectionName}:Name"] = "gridpulse";
        builder.AddValidatedOptions<ProbeOptions>(SectionName);
        using var host = builder.Build();

        Assert.Equal("gridpulse", host.Services.GetRequiredService<IOptions<ProbeOptions>>().Value.Name);
        Assert.True(host.Services.TryValidateStartupOptions<ProbeOptions>());
        Assert.NotNull(host.Services.TryGetValidatedStartupOptions<ProbeOptions>());
    }

    [Fact]
    public void AddValidatedOptions_InvalidConfiguration_TryGetReturnsNullAndWritesFailureToConsole()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.AddValidatedOptions<ProbeOptions>(SectionName);
        using var host = builder.Build();

        // ValidateOnStart raises the failure on the first read of IOptions<T>.Value, which is exactly
        // where TryGetValidatedStartupOptions catches it, reports it, and returns null.
        using var console = new ConsoleErrorCapture();

        Assert.Null(host.Services.TryGetValidatedStartupOptions<ProbeOptions>());

        var written = console.Output;
        Assert.Contains("DataAnnotation validation failed for 'ProbeOptions'", written);
        Assert.Contains("'Name'", written);
        Assert.Contains("The Name field is required", written);
    }

    [Fact]
    public void AddValidatedOptions_InvalidConfiguration_TryValidateReportsFalse()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.AddValidatedOptions<ProbeOptions>(SectionName);
        using var host = builder.Build();

        using var console = new ConsoleErrorCapture();
        Assert.False(host.Services.TryValidateStartupOptions<ProbeOptions>());
    }

    [Fact]
    public async Task AddValidatedOptions_RegistersStartupValidator_ThatRejectsInvalidConfiguration()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.AddValidatedOptions<ProbeOptions>(SectionName);
        using var host = builder.Build();

        // IAsyncStartupValidator is what a host runs before startup hosted services, so this is the
        // surface ValidateOnStart is reachable through. Assert on the validator directly: a bare
        // IHost.StartAsync on an empty host resolves it lazily and was observed not to throw.
        var validator = host.Services.GetRequiredService<IAsyncStartupValidator>();

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(
            () => validator.ValidateAsync(TestContext.Current.CancellationToken));
        Assert.Contains("DataAnnotation validation failed", exception.Message);
        Assert.Contains("The Name field is required", exception.Message);
    }

    [Fact]
    public async Task AddValidatedOptions_RegistersStartupValidator_ThatAcceptsValidConfiguration()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.Configuration[$"{SectionName}:Name"] = "gridpulse";
        builder.AddValidatedOptions<ProbeOptions>(SectionName);
        using var host = builder.Build();

        await host.Services.GetRequiredService<IAsyncStartupValidator>()
            .ValidateAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Redirects Console.Error for the duration of a test so the helper's own reporting can be read
    /// back; restored on dispose so a later test in the same process is unaffected.
    /// </summary>
    private sealed class ConsoleErrorCapture : IDisposable
    {
        private readonly TextWriter _original = Console.Error;
        private readonly StringWriter _captured = new();

        public ConsoleErrorCapture() => Console.SetError(_captured);

        public string Output => _captured.ToString();

        public void Dispose() => Console.SetError(_original);
    }

    private sealed class ProbeOptions
    {
        [Required]
        public string Name { get; set; } = "";
    }
}
