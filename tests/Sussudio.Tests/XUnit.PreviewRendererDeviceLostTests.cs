using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Xunit;

namespace Sussudio.Tests;

// Device removal cannot be triggered on demand on the live rig, so these tests inject each HRESULT through a native
// COM object whose vtable they control and drive the renderer's real Present, ResizeBuffers and shared-device
// adoption code. Failure modes covered:
//   1-4. Present returns DEVICE_REMOVED / DEVICE_RESET / DEVICE_HUNG / DRIVER_INTERNAL_ERROR -> routed to recovery.
//   5.   Present returns a non-loss failure (INVALID_CALL, E_INVALIDARG, E_FAIL) -> not recovery (per-frame failure).
//   8.   ResizeBuffers returns a loss code -> recovered in place, render thread survives; other codes still escape.
//   9.   The capture-shared device is removed -> recovery falls back to a renderer-owned device instead of
//        re-adopting the dead one (which would end the render thread); a healthy shared device is still adopted.
public sealed class PreviewRendererDeviceLostTests
{
    private const int DeviceRemoved = unchecked((int)0x887A0005);
    private const int DeviceHung = unchecked((int)0x887A0006);
    private const int DeviceReset = unchecked((int)0x887A0007);
    private const int DriverInternalError = unchecked((int)0x887A0020);
    private const int InvalidCall = unchecked((int)0x887A0001);
    private const int InvalidArg = unchecked((int)0x80070057);
    private const int Fail = unchecked((int)0x80004005);

    public static TheoryData<int, bool> PresentResults => new()
    {
        { DeviceRemoved, true },
        { DeviceReset, true },
        { DeviceHung, true },
        { DriverInternalError, true },
        { InvalidCall, false },
        { InvalidArg, false },
        { Fail, false },
    };

    [Theory]
    [MemberData(nameof(PresentResults))]
    public void PresentFailureKeepsItsHResultAndRoutesDeviceLossToRecovery(int hresult, bool expectRecovery)
    {
        var fixture = new RendererFixture();
        var swapChain = InjectedComObject.Create(hresult);
        fixture.SetWrapper("_swapChain", swapChain);

        var failure = Assert.ThrowsAny<Exception>(() => fixture.Invoke(
            "PresentAndTrackFrame", null, "test", "first frame", 0L, 0L, 0L, 0L));

        Assert.Equal(hresult, ResultCodeOf(failure));
        Assert.Equal(expectRecovery, fixture.IsDeviceLost(failure));
        Assert.Equal(0L, fixture.Get<long>("_framesRendered"));
    }

    [Theory]
    [MemberData(nameof(PresentResults))]
    public void ResizeBuffersDeviceLossRecoversWithoutEndingTheRenderThread(int hresult, bool expectRecovery)
    {
        var fixture = new RendererFixture();
        var native = InjectedComObject.Create(hresult);
        fixture.SetWrapper("_swapChain", native);
        fixture.SetWrapper("_device", native);
        fixture.SetWrapper("_videoDevice", native);
        fixture.Set("_requestedOutputWidth", 1920);
        fixture.Set("_requestedOutputHeight", 1080);
        // Stop is pending, so recovery returns after its log line instead of rebuilding on the UI thread.
        fixture.Set("_stopRequested", 1);

        if (expectRecovery)
        {
            fixture.Invoke("TryResizeOutputForPendingFrame");
            Assert.Equal(0L, fixture.Get<long>("_outputResizeCount"));
        }
        else
        {
            var failure = Assert.ThrowsAny<Exception>(() => fixture.Invoke("TryResizeOutputForPendingFrame"));
            Assert.Equal(hresult, ResultCodeOf(failure));
        }
    }

    [Theory]
    [InlineData(DeviceRemoved)]
    [InlineData(DeviceReset)]
    [InlineData(DeviceHung)]
    [InlineData(DriverInternalError)]
    public void RemovedSharedDeviceIsNotReadoptedDuringRecovery(int removedReason)
    {
        var fixture = new RendererFixture();
        fixture.SetWrapper("_sharedDevice", InjectedComObject.Create(removedReason));

        var arguments = new object?[] { null };
        var adopted = (bool)fixture.Invoke("TryInitializeWithSharedDevice", arguments)!;

        Assert.False(adopted);
        Assert.Null(fixture.Get<object?>("_device"));
        Assert.Null(fixture.Get<object?>("_deviceContext"));
    }

    [Fact]
    public void HealthySharedDeviceIsStillAdopted()
    {
        var fixture = new RendererFixture();
        fixture.SetWrapper("_sharedDevice", InjectedComObject.Create(0));

        var arguments = new object?[] { null };
        var adopted = (bool)fixture.Invoke("TryInitializeWithSharedDevice", arguments)!;

        Assert.True(adopted);
        Assert.NotNull(fixture.Get<object?>("_device"));
        Assert.NotNull(fixture.Get<object?>("_deviceContext"));
        fixture.DisposeAndClear("_deviceContext");
        fixture.DisposeAndClear("_device");
    }

    [Fact]
    public void StopRequestedDuringResizeBuffersSkipsColorSpaceAndRenderCalls()
    {
        var fixture = new RendererFixture();
        fixture.InitializeForRenderLoop();
        var okSwapChain = ScriptedSwapChainComObject.Create(setMatrixHResults: new[] { 0 }, presentHResults: new[] { 0 });
        var colorSpaceProbe = ScriptedSwapChainComObject.Create(setMatrixHResults: new[] { 0 }, presentHResults: new[] { 0 });
        fixture.SetWrapper("_swapChain", okSwapChain.Pointer);
        fixture.SetWrapper("_swapChain3", colorSpaceProbe.Pointer);
        fixture.SetWrapper("_device", okSwapChain.Pointer);
        fixture.SetWrapper("_videoDevice", okSwapChain.Pointer);
        fixture.Set("_hdrCapableSwapChain", true);
        fixture.Set("_swapChainBound", 1);
        fixture.Set("_stopRequested", 0);
        fixture.Set("_configuredOutputWidth", 1280);
        fixture.Set("_configuredOutputHeight", 720);
        fixture.Set("_requestedOutputWidth", 1920);
        fixture.Set("_requestedOutputHeight", 1080);

        fixture.EnqueueDummyFrame(submissionGeneration: 1);
        fixture.Set("_submissionGeneration", 1L);

        // Simulate Stop() racing while ResizeBuffers runs.
        fixture.Set("_afterResizeBuffers", (Action)(() => fixture.Set("_stopRequested", 1)));

        var keepRunning = (bool)fixture.Invoke("ProcessRenderThreadFrameOrIdle")!;

        Assert.False(keepRunning);
        Assert.Equal(1L, fixture.Get<long>("_framesDropped"));
        Assert.Equal(0L, fixture.Get<long>("_framesRendered"));
        Assert.Equal(0, colorSpaceProbe.OtherCalls);
        Assert.Equal(0, okSwapChain.PresentCalls);
    }

    [Fact]
    public void ApplySwapChainColorSpaceIfDirtySkipsNativeCallWhenStoppedOrUnbound()
    {
        var fixture = new RendererFixture();
        var colorSpaceProbe = ScriptedSwapChainComObject.Create(setMatrixHResults: new[] { 0 }, presentHResults: new[] { 0 });
        fixture.SetWrapper("_swapChain3", colorSpaceProbe.Pointer);
        fixture.Set("_hdrCapableSwapChain", true);
        fixture.Set("_swapChainColorSpaceDirty", 1);

        // Stopped: must not call SetColorSpace1 and must leave dirty flag intact.
        fixture.Set("_stopRequested", 1);
        fixture.Set("_swapChainBound", 1);
        fixture.Invoke("ApplySwapChainColorSpaceIfDirty");
        Assert.Equal(0, colorSpaceProbe.OtherCalls);
        Assert.Equal(1, fixture.Get<int>("_swapChainColorSpaceDirty"));

        // Unbound: must not call SetColorSpace1 and must leave dirty flag intact.
        fixture.Set("_stopRequested", 0);
        fixture.Set("_swapChainBound", 0);
        fixture.Invoke("ApplySwapChainColorSpaceIfDirty");
        Assert.Equal(0, colorSpaceProbe.OtherCalls);
        Assert.Equal(1, fixture.Get<int>("_swapChainColorSpaceDirty"));
    }

    [Fact]
    public void SubmissionGenerationBumpDuringResizeBuffersDropsDequeuedFrameWithoutRendering()
    {
        var fixture = new RendererFixture();
        fixture.InitializeForRenderLoop();
        var okSwapChain = ScriptedSwapChainComObject.Create(setMatrixHResults: new[] { 0 }, presentHResults: new[] { 0 });
        var colorSpaceProbe = ScriptedSwapChainComObject.Create(setMatrixHResults: new[] { 0 }, presentHResults: new[] { 0 });
        fixture.SetWrapper("_swapChain", okSwapChain.Pointer);
        fixture.SetWrapper("_swapChain3", colorSpaceProbe.Pointer);
        fixture.SetWrapper("_device", okSwapChain.Pointer);
        fixture.SetWrapper("_videoDevice", okSwapChain.Pointer);
        fixture.Set("_hdrCapableSwapChain", true);
        fixture.Set("_swapChainBound", 1);
        fixture.Set("_stopRequested", 0);
        fixture.Set("_configuredOutputWidth", 1280);
        fixture.Set("_configuredOutputHeight", 720);
        fixture.Set("_requestedOutputWidth", 1920);
        fixture.Set("_requestedOutputHeight", 1080);

        fixture.EnqueueDummyFrame(submissionGeneration: 1);
        fixture.Set("_submissionGeneration", 1L);

        // Simulate Flashback DropPendingFrames() incrementing _submissionGeneration while ResizeBuffers runs.
        fixture.Set("_afterResizeBuffers", (Action)(() =>
        {
            fixture.Set("_submissionGeneration", 2L);
            fixture.Set("_submissionGenerationDropReason", "flashback-playback");
        }));

        var keepRunning = (bool)fixture.Invoke("ProcessRenderThreadFrameOrIdle")!;

        Assert.True(keepRunning);
        Assert.Equal(1L, fixture.Get<long>("_framesDropped"));
        Assert.Equal(0L, fixture.Get<long>("_framesRendered"));
        Assert.Equal("flashback-playback:stale", fixture.Get<string>("_lastDropReason"));
        Assert.Equal(0, colorSpaceProbe.OtherCalls);
        Assert.Equal(0, okSwapChain.PresentCalls);
    }

    [Fact]
    public void PostResizeTransformFailurePreservesFlagsAndRetriesOnNextPresentWithoutAnotherSizeEvent()
    {
        var fixture = new RendererFixture();
        fixture.InitializeForRenderLoop();
        var swapChain = ScriptedSwapChainComObject.Create(
            setMatrixHResults: new[] { Fail, 0 },
            presentHResults: new[] { 0 });
        fixture.SetWrapper("_swapChain", swapChain.Pointer);
        fixture.Set("_swapChainBound", 1);
        fixture.Set("_stopRequested", 0);
        fixture.Set("_configuredOutputWidth", 2752);
        fixture.Set("_configuredOutputHeight", 1548);
        fixture.Set("_panelLogicalWidth", 1374.0);
        fixture.Set("_panelLogicalHeight", 773.0);
        fixture.Set("_pendingPostResizeTransformUpdate", 1);
        fixture.Set("_compositionTransformDirty", 0);

        var frame = fixture.CreateDummyFrame(submissionGeneration: 1);

        // First PresentAndTrackFrame fails inside SetMatrixTransform (non-device-loss E_FAIL):
        // both retry flags must remain armed and Present must not run.
        var failure = Assert.ThrowsAny<Exception>(() => fixture.Invoke(
            "PresentAndTrackFrame", frame, "test", "first frame", 0L, 0L, 0L, 0L));
        Assert.Equal(Fail, ResultCodeOf(failure));
        Assert.Equal(1, swapChain.SetMatrixCalls);
        Assert.Equal(0, swapChain.PresentCalls);
        Assert.Equal(1, fixture.Get<int>("_pendingPostResizeTransformUpdate"));
        Assert.Equal(1, fixture.Get<int>("_compositionTransformDirty"));

        // Second PresentAndTrackFrame succeeds without any new OnPanelSizeChanged call:
        // SetMatrixTransform retries, Present runs, and both flags clear.
        fixture.Invoke("PresentAndTrackFrame", frame, "test", "first frame", 0L, 0L, 0L, 0L);
        Assert.Equal(2, swapChain.SetMatrixCalls);
        Assert.Equal(1, swapChain.PresentCalls);
        Assert.Equal(0, fixture.Get<int>("_pendingPostResizeTransformUpdate"));
        Assert.Equal(0, fixture.Get<int>("_compositionTransformDirty"));
    }

    private static int ResultCodeOf(Exception failure)
    {
        var resultCode = failure.GetType().GetProperty("ResultCode")
            ?? throw new InvalidOperationException($"{failure.GetType().Name} does not carry a native result: {failure.Message}");
        var result = resultCode.GetValue(failure)!;
        return (int)result.GetType().GetProperty("Code")!.GetValue(result)!;
    }

    // Holds an uninitialized renderer: no panel, no dispatcher, no real device. Only the fields the exercised paths
    // read are populated.
    private sealed class RendererFixture
    {
        private const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private readonly Type _rendererType = SussudioAssembly.Load().GetType(
            "Sussudio.Services.Preview.D3D11PreviewRenderer", throwOnError: true)!;
        private readonly object _renderer;

        public RendererFixture()
        {
            _renderer = RuntimeHelpers.GetUninitializedObject(_rendererType);
            Set("_lifecycleLock", new object());
            Set("_configuredOutputWidth", 1);
            Set("_configuredOutputHeight", 1);
            Set("_requestedOutputWidth", 1);
            Set("_requestedOutputHeight", 1);
        }

        public void SetWrapper(string name, IntPtr nativePointer)
            => Set(name, Activator.CreateInstance(Field(name).FieldType, nativePointer));

        public void InitializeForRenderLoop()
        {
            Set("_frameReadyEvent", new ManualResetEventSlim(false));
            Set("_pendingFrames", Activator.CreateInstance(Field("_pendingFrames").FieldType));
            Set("_presentCadenceLock", new object());
            Set("_presentFrameTimeHistory", Activator.CreateInstance(Field("_presentFrameTimeHistory").FieldType, new object?[] { 64, null }));
            Set("_presentIntervalWindowMs", new double[16]);
            Set("_pipelineLatencyLock", new object());
            Set("_pipelineLatencyWindowMs", new double[16]);
            Set("_renderCpuTimingLock", new object());
            Set("_inputUploadCpuTimingWindowMs", new double[16]);
            Set("_renderSubmitCpuTimingWindowMs", new double[16]);
            Set("_presentCallTimingWindowMs", new double[16]);
            Set("_renderTotalCpuTimingWindowMs", new double[16]);
            Set("_frameLatencyWaitTimingLock", new object());
            Set("_frameLatencyWaitTimingWindowMs", new double[16]);
            Set("_slowFrameDiagnosticsLock", new object());
            Set("_slowFrameDiagnostics", Array.CreateInstance(Field("_slowFrameDiagnostics").FieldType.GetElementType()!, 16));
            Set("_dxgiFrameStatisticsLock", new object());
            Set("_firstFrameRaised", 1);
            Set("_externalInputViews", Activator.CreateInstance(Field("_externalInputViews").FieldType));
            Set("_inputViews", Array.CreateInstance(Field("_inputViews").FieldType.GetElementType()!, 0));
            Set("_hdrYPlaneSRVs", Array.CreateInstance(Field("_hdrYPlaneSRVs").FieldType.GetElementType()!, 0));
            Set("_hdrUVPlaneSRVs", Array.CreateInstance(Field("_hdrUVPlaneSRVs").FieldType.GetElementType()!, 0));
            Set("_hdrStagingTextures", Array.CreateInstance(Field("_hdrStagingTextures").FieldType.GetElementType()!, 0));
            Set("_hdrInputTextures", Array.CreateInstance(Field("_hdrInputTextures").FieldType.GetElementType()!, 0));
        }

        public object CreateDummyFrame(long submissionGeneration)
        {
            var pendingFrameType = _rendererType.GetNestedType("PendingFrame", BindingFlags.NonPublic)!;
            var ctor = pendingFrameType.GetConstructors()[0];
            var frame = ctor.Invoke(new object?[]
            {
                null, 0, null, 0, 1920, 1080, false, 0L, 1L, 1L, 0L, 0L, null, IntPtr.Zero, IntPtr.Zero, null, null, false
            });
            pendingFrameType.GetProperty("SubmissionGeneration")!.SetValue(frame, submissionGeneration);
            return frame;
        }

        public void EnqueueDummyFrame(long submissionGeneration)
        {
            var frame = CreateDummyFrame(submissionGeneration);
            var queue = Get<object>("_pendingFrames");
            queue.GetType().GetMethod("Enqueue")!.Invoke(queue, new[] { frame });
            Set("_pendingFrameCount", 1);
        }

        public void DisposeAndClear(string name)
        {
            ((IDisposable)Get<object>(name)).Dispose();
            Set(name, null);
        }

        public bool IsDeviceLost(Exception failure)
            => (bool)(_rendererType.GetMethod("IsDeviceLostException", BindingFlags.Static | BindingFlags.NonPublic)
                ?? throw new MissingMethodException(_rendererType.FullName, "IsDeviceLostException"))
                .Invoke(null, BindingFlags.DoNotWrapExceptions, null, new object[] { failure }, null)!;

        public void Set(string name, object? value) => Field(name).SetValue(_renderer, value);

        public T Get<T>(string name) => (T)Field(name).GetValue(_renderer)!;

        public object? Invoke(string name, params object?[] values)
            => (_rendererType.GetMethod(name, InstanceFlags)
                ?? throw new MissingMethodException(_rendererType.FullName, name))
                .Invoke(_renderer, BindingFlags.DoNotWrapExceptions, null, values, null);

        private FieldInfo Field(string name)
            => _rendererType.GetField(name, InstanceFlags) ?? throw new MissingFieldException(_rendererType.FullName, name);
    }

    // A native COM object for HRESULT injection. IUnknown is inert (no lifetime), ID3D11Device::GetImmediateContext
    // hands back the object itself, and every other slot returns the injected HRESULT: x64 has a single calling
    // convention with caller-cleaned arguments, so one stub can answer slots with different parameter lists
    // (Present, ResizeBuffers, GetDeviceRemovedReason, ...). The memory is never freed: an undisposed Vortice wrapper's
    // finalizer may still call Release through it after the test ends.
    private static unsafe class InjectedComObject
    {
        private const int SlotCount = 64;
        private const int D3D11DeviceGetImmediateContextSlot = 40;
        private static readonly IntPtr SharedVtable = CreateVtable();

        public static IntPtr Create(int hresult)
        {
            var instance = (IntPtr*)Marshal.AllocHGlobal(2 * IntPtr.Size);
            instance[0] = SharedVtable;
            instance[1] = hresult;
            return (IntPtr)instance;
        }

        private static IntPtr CreateVtable()
        {
            var slots = (IntPtr*)Marshal.AllocHGlobal(SlotCount * IntPtr.Size);
            slots[0] = (IntPtr)(delegate* unmanaged<IntPtr, Guid*, IntPtr*, int>)&QueryInterface;
            slots[1] = (IntPtr)(delegate* unmanaged<IntPtr, uint>)&InertReference;
            slots[2] = (IntPtr)(delegate* unmanaged<IntPtr, uint>)&InertReference;
            for (var slot = 3; slot < SlotCount; slot++)
            {
                slots[slot] = (IntPtr)(delegate* unmanaged<IntPtr, int>)&ReturnInjected;
            }

            slots[D3D11DeviceGetImmediateContextSlot] = (IntPtr)(delegate* unmanaged<IntPtr, IntPtr*, void>)&GetImmediateContext;
            return (IntPtr)slots;
        }

        [UnmanagedCallersOnly]
        private static int QueryInterface(IntPtr self, Guid* interfaceId, IntPtr* result)
        {
            *result = IntPtr.Zero;
            return unchecked((int)0x80004002); // E_NOINTERFACE
        }

        [UnmanagedCallersOnly]
        private static uint InertReference(IntPtr self) => 1;

        [UnmanagedCallersOnly]
        private static int ReturnInjected(IntPtr self) => (int)((IntPtr*)self)[1];

        [UnmanagedCallersOnly]
        private static void GetImmediateContext(IntPtr self, IntPtr* context) => *context = self;
    }

    // Native COM stub for IDXGISwapChain1/2/3 where QueryInterface returns self,
    // Present (slot 8) and SetMatrixTransform (slot 34) follow scripted HRESULT sequences,
    // and every other method (such as ResizeBuffers slot 13 or SetColorSpace1) returns S_OK
    // while incrementing OtherCalls so tests can assert exact native call behavior.
    private sealed unsafe class ScriptedSwapChainComObject
    {
        private const int SlotCount = 64;
        private const int PresentSlot = 8;
        private const int SetMatrixTransformSlot = 34;
        private static readonly IntPtr SharedVtable = CreateVtable();
        private static readonly ConcurrentDictionary<IntPtr, ScriptedSwapChainComObject> Instances = new();

        private readonly int[] _setMatrixHResults;
        private readonly int[] _presentHResults;

        public IntPtr Pointer { get; }
        public int SetMatrixCalls { get; private set; }
        public int PresentCalls { get; private set; }
        public int OtherCalls { get; private set; }

        private ScriptedSwapChainComObject(int[] setMatrixHResults, int[] presentHResults)
        {
            _setMatrixHResults = setMatrixHResults;
            _presentHResults = presentHResults;
            var instance = (IntPtr*)Marshal.AllocHGlobal(IntPtr.Size);
            instance[0] = SharedVtable;
            Pointer = (IntPtr)instance;
            Instances[Pointer] = this;
        }

        public static ScriptedSwapChainComObject Create(int[] setMatrixHResults, int[] presentHResults)
            => new(setMatrixHResults, presentHResults);

        private int NextSetMatrixResult()
        {
            var index = SetMatrixCalls++;
            return _setMatrixHResults[Math.Min(index, _setMatrixHResults.Length - 1)];
        }

        private int NextPresentResult()
        {
            var index = PresentCalls++;
            return _presentHResults[Math.Min(index, _presentHResults.Length - 1)];
        }

        private int RecordOtherCall()
        {
            OtherCalls++;
            return 0;
        }

        private static IntPtr CreateVtable()
        {
            var slots = (IntPtr*)Marshal.AllocHGlobal(SlotCount * IntPtr.Size);
            slots[0] = (IntPtr)(delegate* unmanaged<IntPtr, Guid*, IntPtr*, int>)&QueryInterface;
            slots[1] = (IntPtr)(delegate* unmanaged<IntPtr, uint>)&InertReference;
            slots[2] = (IntPtr)(delegate* unmanaged<IntPtr, uint>)&InertReference;
            for (var slot = 3; slot < SlotCount; slot++)
            {
                slots[slot] = (IntPtr)(delegate* unmanaged<IntPtr, int>)&OnOtherCall;
            }

            slots[PresentSlot] = (IntPtr)(delegate* unmanaged<IntPtr, uint, uint, int>)&OnPresent;
            slots[SetMatrixTransformSlot] = (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, int>)&OnSetMatrixTransform;
            return (IntPtr)slots;
        }

        [UnmanagedCallersOnly]
        private static int QueryInterface(IntPtr self, Guid* interfaceId, IntPtr* result)
        {
            *result = self;
            return 0; // S_OK
        }

        [UnmanagedCallersOnly]
        private static uint InertReference(IntPtr self) => 1;

        [UnmanagedCallersOnly]
        private static int OnPresent(IntPtr self, uint syncInterval, uint flags)
            => Instances.TryGetValue(self, out var obj) ? obj.NextPresentResult() : 0;

        [UnmanagedCallersOnly]
        private static int OnSetMatrixTransform(IntPtr self, IntPtr matrix)
            => Instances.TryGetValue(self, out var obj) ? obj.NextSetMatrixResult() : 0;

        [UnmanagedCallersOnly]
        private static int OnOtherCall(IntPtr self)
            => Instances.TryGetValue(self, out var obj) ? obj.RecordOtherCall() : 0;
    }
}
