using Microsoft.Extensions.Options;
using Pressroom.Contracts;
using Pressroom.Rendering;
using Pressroom.Server.Infrastructure;
using Pressroom.Server.Jobs;
using Xunit;

namespace Pressroom.Server.Tests;

public sealed class CapacityTests
{
    private static RenderCoordinator Coordinator(FakeRenderer renderer, int concurrency)
        => new(renderer, Options.Create(new RenderSettings { Concurrency = concurrency }));

    [Fact]
    public async Task BackgroundWorkLeavesTheReserveForSynchronousRequests()
    {
        var renderer = new FakeRenderer();
        var coordinator = Coordinator(renderer, 3);
        using var first = coordinator.TryReserveBackground(1);
        using var second = coordinator.TryReserveBackground(1);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(coordinator.TryReserveBackground(1));
        // The slot that background work may not take is there for a synchronous render.
        await coordinator.RenderAsync(new() { Html = "<p>Interactive</p>" }, TestContext.Current.CancellationToken);
        Assert.Equal(1, renderer.Calls);
        Assert.Equal(0, coordinator.WaitingSync);
        second.Dispose();
        using var third = coordinator.TryReserveBackground(1);
        Assert.NotNull(third);
    }

    [Fact]
    public void BackgroundWorkWaitsForAReadyRenderer()
    {
        var renderer = new FakeRenderer { Ready = false };
        var coordinator = Coordinator(renderer, 2);
        Assert.Null(coordinator.TryReserveBackground(0));
        renderer.Ready = true;
        using var lease = coordinator.TryReserveBackground(0);
        Assert.NotNull(lease);
    }

    [Fact]
    public void ReleasingABackgroundLeaseTwiceFreesOneSlot()
    {
        var coordinator = Coordinator(new FakeRenderer(), 2);
        var first = coordinator.TryReserveBackground(0);
        using var second = coordinator.TryReserveBackground(0);
        Assert.NotNull(first);
        Assert.NotNull(second);
        first.Dispose();
        first.Dispose();
        using var third = coordinator.TryReserveBackground(0);
        Assert.NotNull(third);
        Assert.Null(coordinator.TryReserveBackground(0));
    }

    [Fact]
    public void ReleasingAnAdmissionPermitTwiceFreesOnePlace()
    {
        using var gate = new AdmissionGate(Options.Create(new RenderSettings { Concurrency = 1, QueueLimit = 1 }));
        Assert.Equal(2, gate.Limit);
        var first = gate.TryEnter();
        using var second = gate.TryEnter();
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(gate.TryEnter());
        first.Dispose();
        first.Dispose();
        Assert.Equal(1, gate.Admitted);
        using var third = gate.TryEnter();
        Assert.NotNull(third);
        Assert.Null(gate.TryEnter());
        Assert.Equal(2, gate.Admitted);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4096)]
    [InlineData(1 << 20)]
    public async Task BodyOfExactlyTheLimitIsReadAndOneByteMoreIsRefused(int bytesPerRead)
    {
        const int limit = 20_000;
        var exact = Enumerable.Range(0, limit).Select(index => (byte)index).ToArray();
        using var body = await BoundedBodyReader.ReadAsync(new SlowStream(exact, bytesPerRead), limit, TestContext.Current.CancellationToken);
        Assert.Equal(exact, body.ToArray());
        await Assert.ThrowsAsync<BodyLimitExceededException>(() =>
            BoundedBodyReader.ReadAsync(new SlowStream(new byte[limit + 1], bytesPerRead), limit, TestContext.Current.CancellationToken));
    }

    /// <summary>Hands out at most a fixed number of bytes for each read, as a network body arrives.</summary>
    private sealed class SlowStream(byte[] bytes, int bytesPerRead) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(buffer.Length, bytesPerRead)], cancellationToken);
    }
}
