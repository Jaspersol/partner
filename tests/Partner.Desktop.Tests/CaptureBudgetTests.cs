using Partner.Desktop.Capture;

namespace Partner.Desktop.Tests;

public sealed class CaptureBudgetTests
{
    [Fact]
    public async Task Timed_out_native_calls_keep_both_slots_until_they_finish()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<CaptureResult> Capture() => GdiScreenCapture.WithBudgetAsync(async _ =>
        {
            if (Interlocked.Increment(ref calls) == 2) started.TrySetResult();
            await release.Task;
            return CaptureResult.Failed("test", "native capture finished");
        }, cancellation.Token, TimeSpan.FromMilliseconds(500));

        var workers = new[] { Capture(), Capture() };
        try
        {
            await started.Task.WaitAsync(cancellation.Token);
            Assert.All(await Task.WhenAll(workers), frame => Assert.Equal("capture.timeout", frame.Method));
            var third = await Capture();
            Assert.Equal("capture.timeout", third.Method);
            Assert.Equal(2, calls);
        }
        finally
        {
            release.TrySetResult();
        }

        var recovered = await GdiScreenCapture.WithBudgetAsync(_ => Task.FromResult(CaptureResult.Failed("test", "slot recovered")),
            cancellation.Token);
        Assert.Equal("test", recovered.Method);
    }
}
