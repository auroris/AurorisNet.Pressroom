using System.Diagnostics;
using Pressroom.Rendering;
using Xunit;

namespace Pressroom.Rendering.Tests;

public sealed class LinuxProcessTests
{
    public static bool IsLinux => OperatingSystem.IsLinux();

    [Fact(SkipUnless = nameof(IsLinux), Skip = "Linux process ownership test.")]
    public async Task FailedShutdownKillsGrandchildrenAndPreservesUnrelatedProcesses()
    {
        using var unrelated = Process.Start(new ProcessStartInfo("/bin/sleep") { ArgumentList = { "60" }, UseShellExecute = false })!;
        // The tracked shell starts a child shell that ignores SIGTERM, and that child starts the grandchild.
        using var parent = Process.Start(new ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", "sh -c 'trap \"\" TERM; sleep 60 & echo grandchild=$!; wait' & echo child=$!; wait" },
            UseShellExecute = false, RedirectStandardOutput = true
        })!;
        try
        {
            var descendants = new Dictionary<string, int>();
            while (descendants.Count < 2)
            {
                var line = await parent.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken)
                    ?? throw new InvalidOperationException("The test process tree ended before it reported its process ids.");
                var parts = line.Split('=');
                descendants[parts[0]] = int.Parse(parts[1]);
            }
            Assert.Equal(new[] { "child", "grandchild" }, descendants.Keys.Order());
            var tree = new LinuxProcessTree(parent.Id);
            tree.CaptureDescendants();
            Assert.True(await tree.TerminateAsync(TimeSpan.FromSeconds(3)));
            Assert.False(unrelated.HasExited);
            await parent.WaitForExitAsync(TestContext.Current.CancellationToken);
            foreach (var (name, id) in descendants)
                Assert.True(await IsGoneOrZombieAsync(id), $"The {name} process {id} survived the shutdown.");
        }
        finally
        {
            if (!parent.HasExited) parent.Kill(true);
            if (!unrelated.HasExited) unrelated.Kill();
            await unrelated.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
    }

    /// <summary>A killed process stays in /proc as a zombie until its parent collects it.</summary>
    private static async Task<bool> IsGoneOrZombieAsync(int id)
    {
        try
        {
            var stat = await File.ReadAllTextAsync($"/proc/{id}/stat", TestContext.Current.CancellationToken);
            return stat[stat.LastIndexOf(')') + 2] is 'Z' or 'X';
        }
        catch (IOException)
        {
            return true;
        }
    }
}
