using System;
using System.Windows.Threading;
using PipSentry.Capture;
using PipSentry.Interop;
using Xunit;

namespace PipSentry.Tests;

public class CaptureSessionTests
{
    [Theory]
    [InlineData(false, 15)]
    [InlineData(true, 120)]
    public void RuntimeFallbackRestoresLiveOptionsBeforeStarting(bool paused, int fps)
    {
        var primary = new TestEngine();
        var fallback = new TestEngine();
        using var controller = new CaptureController(Dispatcher.CurrentDispatcher, () => primary, () => fallback);
        controller.Start(new WindowInfo(), null, 60);
        var selection = new RegionSelection(new PixelRect(480, 270, 240, 120), 960, 540);
        controller.SetSelection(selection);
        controller.SetOutputSize(80, 40);
        controller.SetCaptureCursor(true);
        controller.SetFps(fps);
        if (paused) controller.Pause();
        primary.Fail();
        Drain();

        Assert.True(controller.CompatibilityMode);
        Assert.Equal((selection, Math.Min(fps, 30), (80, 40), true, paused), fallback.OptionsAtStart);
        Assert.Equal(paused ? CaptureState.Paused : CaptureState.Running, controller.State);
        Assert.Equal(new PixelRect(320, 180, 160, 80), fallback.OptionsAtStart.Item1.Resolve(640, 360));
    }

    [Fact]
    public void ReplacingSourceDiscardsQueuedFramesAndErrorsFromPreviousEngine()
    {
        var first = new TestEngine();
        var second = new TestEngine();
        int starts = 0, delivered = 0, returned = 0;
        using var controller = new CaptureController(Dispatcher.CurrentDispatcher,
            () => starts++ == 0 ? first : second, () => throw new Exception("Unexpected fallback"));
        controller.FrameReady += _ => delivered++;
        controller.Start(new WindowInfo(), null, 30);
        first.Frame(() => returned++);
        first.Fail();
        first.Close();
        controller.Start(new WindowInfo(), null, 30);
        second.Frame(() => returned++);
        Drain();
        Assert.Equal(CaptureState.Running, controller.State);
        Assert.Equal(1, delivered);
        Assert.Equal(2, returned);
    }

    [Fact]
    public void PauseKeepsAlreadyQueuedFramesOffTheFrozenImage()
    {
        var engine = new TestEngine();
        using var controller = new CaptureController(Dispatcher.CurrentDispatcher, () => engine, () => new TestEngine());
        int delivered = 0, returned = 0;
        controller.FrameReady += _ => delivered++;
        controller.Start(new WindowInfo(), null, 30);
        engine.Frame(() => returned++);
        controller.Pause();
        Drain();
        Assert.Equal(0, delivered);
        Assert.Equal(1, returned);
    }

    private static void Drain()
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private sealed class TestEngine : ICaptureEngine
    {
        public event Action<CapturedFrame>? FrameReady;
        public event Action<Exception>? Failed;
        public event Action? SourceClosed;
        public event Action<int, int>? SourceSizeChanged;
        private (int, int) _output;
        private bool _cursor, _paused;
        public (RegionSelection, int, (int, int), bool, bool) OptionsAtStart { get; private set; }

        public void Start(WindowInfo source, RegionSelection selection, int fps)
        {
            OptionsAtStart = (selection, fps, _output, _cursor, _paused);
            SourceSizeChanged?.Invoke(640, 360);
        }
        public void Start(WindowInfo source, PixelRect? region, int fps) => Start(source, new RegionSelection(region), fps);
        public void SetRegion(PixelRect? region) { }
        public void SetSelection(RegionSelection selection) { }
        public void SetFps(int fps) { }
        public void SetOutputSize(int width, int height) => _output = (width, height);
        public void SetCaptureCursor(bool enabled) => _cursor = enabled;
        public void SetPaused(bool paused) => _paused = paused;
        public void Frame(Action returned) => FrameReady?.Invoke(new CapturedFrame(new byte[16], 2, 2, 0, _ => returned()));
        public void Fail() => Failed?.Invoke(new InvalidOperationException("Device lost"));
        public void Close() => SourceClosed?.Invoke();
        public void Dispose() { }
    }
}
