using System;
using System.Collections.Generic;
using System.Threading;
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

    [Fact]
    public void AStalledDispatcherDeliversOnlyTheNewestFrameAndReturnsEveryBuffer()
    {
        var engine = new TestEngine();
        using var controller = new CaptureController(Dispatcher.CurrentDispatcher, () => engine, () => new TestEngine());
        var returned = new List<int>();
        var displayed = new List<long>();
        controller.Start(new WindowInfo(), null, 30);
        controller.FrameReady += f =>
        {
            displayed.Add(f.Timestamp);
            if (f.Timestamp == 3) engine.Frame(() => returned.Add(4), 4);
        };
        foreach (int i in new[] { 1, 2, 3 }) engine.Frame(() => returned.Add(i), i);
        Assert.Equal(new[] { 1, 2 }, returned);
        Assert.Empty(displayed);
        Drain();
        Assert.Equal(new long[] { 3, 4 }, displayed);
        Assert.Equal(new[] { 1, 2, 3, 4 }, returned);
        Assert.Equal(2, controller.DroppedFrames);
    }

    [Fact]
    public void ResumingBeforeTheDispatcherRunsCannotPaintThePrePauseFrame()
    {
        var engine = new TestEngine();
        using var controller = new CaptureController(Dispatcher.CurrentDispatcher, () => engine, () => new TestEngine());
        int returned = 0;
        controller.Start(new WindowInfo(), null, 30);
        engine.Frame(() => returned++);
        controller.Pause();
        controller.Resume();
        Drain();
        Assert.Equal(1, returned);
        Assert.Equal(0, controller.DeliveredFrames);
    }

    [Fact]
    public void ShuttingDownTheDispatcherReleasesThePendingFrame()
    {
        int returned = 0, releasedAtShutdown = 0, delivered = 0;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var engine = new TestEngine();
            using var controller = new CaptureController(dispatcher, () => engine, () => new TestEngine());
            controller.Start(new WindowInfo(), null, 30);
            engine.Frame(() => returned++);
            dispatcher.InvokeShutdown();
            releasedAtShutdown = returned;
            engine.Frame(() => returned++);
            delivered = controller.DeliveredFrames;
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, releasedAtShutdown);
        Assert.Equal(2, returned);
        Assert.Equal(0, delivered);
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
        public void Frame(Action returned, int timestamp = 0) =>
            FrameReady?.Invoke(new CapturedFrame(new byte[16], 2, 2, timestamp, _ => returned()));
        public void Fail() => Failed?.Invoke(new InvalidOperationException("Device lost"));
        public void Close() => SourceClosed?.Invoke();
        public void Dispose() { }
    }
}
