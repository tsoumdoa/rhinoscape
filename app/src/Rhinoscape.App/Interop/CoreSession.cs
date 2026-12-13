using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rhinoscape.App.Interop;

public sealed class CoreException(RsStatus status, string function, string message)
    : Exception($"{function} failed with {status}: {message}")
{
    public RsStatus Status { get; } = status;
    public string Function { get; } = function;
    public string NativeMessage { get; } = message;
}

public sealed record DeviceInfo(RsDeviceKind Kind, string Name, string Id, ulong MemoryBytes);

public sealed record SessionInfo(RsBackendKind Backend, RsDeviceKind Device, string DeviceName, RsDenoiserDevice Denoiser,
                                 string? FallbackReason = null);

public sealed record SessionOptions(
    RsBackendKind Backend = RsBackendKind.Auto,
    RsDeviceKind Device = RsDeviceKind.Auto,
    string? DeviceId = null,
    RsDenoiserDevice Denoiser = RsDenoiserDevice.Auto,
    uint Threads = 0);

/// <summary>
/// Safe owner of one rs_session. Every call except frame and status reads is serialised by
/// an internal lock (core.h requires callers to serialise per session); frame
/// reads are concurrency-safe in the core and, per core.h, must NOT be made under
/// that lock (blocking calls wait for an in-flight frame callback). Every non-OK
/// status becomes a <see cref="CoreException"/> carrying rs_last_error().
/// Requires core API 0.6+ for adjustable line weight.
/// The frame callback is a static UnmanagedCallersOnly function; the session is
/// rooted with a GCHandle passed as the callback's user pointer until Dispose.
/// <see cref="FrameAvailable"/> is raised on the core's render thread and must
/// not call back into the session (use the read methods from another thread).
/// Reads hold a shared reader lock; <see cref="Dispose"/> takes it exclusively
/// before rs_session_destroy, so a read never runs on a freed session (core.h:
/// destroy must not race with reads). Reads after Dispose throw
/// <see cref="ObjectDisposedException"/>.
/// </summary>
public sealed unsafe class CoreSession : IDisposable
{
    private readonly object _gate = new();      // serialises all session calls
    private readonly object _frameLock = new(); // guards _latest; taken by the render thread
    // Shared by frame reads, exclusive while Dispose invalidates the handle.
    private readonly ReaderWriterLockSlim _readers = new(LockRecursionPolicy.SupportsRecursion);
    private nint _handle;
    private GCHandle _self;
    private rs_frame_info _latest;
    private long _frameCounter;

    /// <summary>Raised on the render thread whenever the core reports a new frame.</summary>
    public event Action<rs_frame_info>? FrameAvailable;

    private readonly RsDeviceKind _requestedDevice;
    private string? _fallbackReason;
    private bool _usedGpu;

    private CoreSession(nint handle, RsDeviceKind requestedDevice)
    {
        _requestedDevice = requestedDevice;
        _handle = handle;
        _self = GCHandle.Alloc(this, GCHandleType.Normal);
        Check(NativeMethods.rs_set_frame_callback(_handle, &OnFrame, (void*)GCHandle.ToIntPtr(_self)), "rs_set_frame_callback");
    }

    // ---- library-level ----

    public static (int Major, int Minor) ApiVersion
    {
        get { var v = NativeMethods.rs_api_version(); return ((int)(v >> 16), (int)(v & 0xFFFF)); }
    }

    public static bool BackendAvailable(RsBackendKind backend) => NativeMethods.rs_backend_available(backend) != 0;

    public static IReadOnlyList<DeviceInfo> GetDevices(RsBackendKind backend)
    {
        uint count;
        Check(NativeMethods.rs_device_count(backend, &count), "rs_device_count");
        var list = new List<DeviceInfo>((int)count);
        for (uint i = 0; i < count; i++)
        {
            var d = rs_device_info.Create();
            Check(NativeMethods.rs_device_get(backend, i, &d), "rs_device_get");
            list.Add(new DeviceInfo(d.kind, d.Name, d.Id, d.memory_bytes));
        }
        return list;
    }

    /// <summary>Older cores silently ignore the new material, lighting and look fields.</summary>
    public static readonly (int Major, int Minor) MinimumApi = (0, 6);

    public static CoreSession Create(SessionOptions? options = null)
    {
        var (major, minor) = ApiVersion;
        if (major != MinimumApi.Major || minor < MinimumApi.Minor)
            throw new CoreException(RsStatus.Unsupported, "rs_api_version",
                $"core API {major}.{minor} found, this app needs {MinimumApi.Major}.{MinimumApi.Minor}+ (rebuild core/)");
        options ??= new SessionOptions();
        var desc = rs_session_desc.Create();
        desc.backend = options.Backend;
        desc.device = options.Device;
        desc.denoiser = options.Denoiser;
        desc.threads = options.Threads;
        using var deviceId = new Utf8(options.DeviceId);
        desc.device_id = deviceId.Pointer;
        nint handle;
        Check(NativeMethods.rs_session_create(&desc, &handle), "rs_session_create");
        if (handle == 0) throw new CoreException(RsStatus.Internal, "rs_session_create", "returned a null session");
        try { return new CoreSession(handle, options.Device); }
        catch { NativeMethods.rs_session_destroy(handle); throw; }
    }

    // ---- session ----

    public SessionInfo GetInfo()
    {
        lock (_gate)
        {
            var info = rs_session_info.Create();
            Check(NativeMethods.rs_session_get_info(Handle, &info), "rs_session_get_info");
            if (info.device != RsDeviceKind.Cpu) _usedGpu = true;
            else if (info.backend == RsBackendKind.Cycles && _requestedDevice != RsDeviceKind.Cpu)
                _fallbackReason ??= _usedGpu ? "GPU rendering stopped. Recovered on CPU."
                    : DescribeCpuFallback(_requestedDevice);
            return new SessionInfo(info.backend, info.device, info.DeviceName, info.denoiser,
                info.device == RsDeviceKind.Cpu ? _fallbackReason : null);
        }
    }

    private static string DescribeCpuFallback(RsDeviceKind requested)
    {
        try
        {
            var gpus = GetDevices(RsBackendKind.Cycles).Where(d => d.Kind != RsDeviceKind.Cpu &&
                (requested == RsDeviceKind.Auto || d.Kind == requested)).ToList();
            if (gpus.Count == 0) return "No compatible GPU detected. Rendering on CPU.";
            if (gpus.All(d => d.Name.Contains("no HIP kernel", StringComparison.OrdinalIgnoreCase)))
                return $"Rendering on CPU. {string.Join(", ", gpus.Select(d => d.Name))}";
        }
        catch (CoreException) { /* Diagnostics must not block a working CPU session. */ }
        return "GPU initialization unavailable. Rendering on CPU.";
    }

    /// <summary>The latest frame info reported by the callback (struct_size 0 before the first frame).</summary>
    public rs_frame_info LatestFrame { get { lock (_frameLock) return _latest; } }

    /// <summary>Monotonic count of frame callbacks; cheap change detection for pollers.</summary>
    public long FrameCounter => Interlocked.Read(ref _frameCounter);

    // ---- staged scene edits ----

    public void ClearScene() { lock (_gate) Check(NativeMethods.rs_scene_clear(Handle), "rs_scene_clear"); }

    public void SetMesh(ulong meshId, ReadOnlySpan<float> positions, ReadOnlySpan<float> normals, ReadOnlySpan<float> uvs, ReadOnlySpan<uint> indices)
    {
        if (positions.Length % 3 != 0) throw new ArgumentException("positions must be xyz triples", nameof(positions));
        if (indices.Length % 3 != 0) throw new ArgumentException("indices must be triangles", nameof(indices));
        uint vertexCount = (uint)(positions.Length / 3);
        if (!normals.IsEmpty && normals.Length != positions.Length) throw new ArgumentException("normals must match positions", nameof(normals));
        if (!uvs.IsEmpty && uvs.Length != vertexCount * 2) throw new ArgumentException("uvs must be 2 per vertex", nameof(uvs));
        fixed (float* p = positions)
        fixed (float* n = normals)
        fixed (float* t = uvs)
        fixed (uint* idx = indices)
        {
            var desc = rs_mesh_desc.Create();
            desc.positions = p;
            desc.normals = normals.IsEmpty ? null : n;
            desc.uvs = uvs.IsEmpty ? null : t;
            desc.vertex_count = vertexCount;
            desc.indices = idx;
            desc.triangle_count = (uint)(indices.Length / 3);
            lock (_gate) Check(NativeMethods.rs_mesh_set(Handle, meshId, &desc), "rs_mesh_set");
        }
    }

    public void RemoveMesh(ulong meshId) { lock (_gate) Check(NativeMethods.rs_mesh_remove(Handle, meshId), "rs_mesh_remove"); }

    public void SetInstance(ulong instanceId, in rs_instance_desc desc)
    {
        var copy = desc;
        copy.struct_size = (uint)sizeof(rs_instance_desc);
        lock (_gate) Check(NativeMethods.rs_instance_set(Handle, instanceId, &copy), "rs_instance_set");
    }

    public void RemoveInstance(ulong instanceId) { lock (_gate) Check(NativeMethods.rs_instance_remove(Handle, instanceId), "rs_instance_remove"); }

    /// <param name="baseColorTexture">UTF-8 path or null; overrides desc.base_color_texture.</param>
    /// <param name="textures">API 0.5 texture records (their path is ignored); overrides desc.textures.</param>
    /// <param name="texturePaths">Path of each texture record, same length as <paramref name="textures"/>.</param>
    public void SetMaterial(uint materialId, in rs_material_desc desc, string? baseColorTexture = null,
                            rs_texture_desc[]? textures = null, string?[]? texturePaths = null)
    {
        int n = textures?.Length ?? 0;
        if (n != (texturePaths?.Length ?? 0)) throw new ArgumentException("textures and texturePaths differ in length");
        var copy = desc;
        copy.struct_size = (uint)sizeof(rs_material_desc);
        using var tex = new Utf8(baseColorTexture);
        copy.base_color_texture = tex.Pointer;
        var native = n == 0 ? null : (rs_texture_desc[])textures!.Clone();
        var paths = new Utf8[n];
        try
        {
            for (int i = 0; i < n; i++)
            {
                paths[i] = new Utf8(texturePaths![i]);
                native![i].struct_size = (uint)sizeof(rs_texture_desc);
                native[i].path = paths[i].Pointer;
            }
            fixed (rs_texture_desc* p = native)
            {
                copy.textures = p;
                copy.texture_count = (uint)n;
                lock (_gate) Check(NativeMethods.rs_material_set(Handle, materialId, &copy), "rs_material_set");
            }
        }
        finally
        {
            foreach (var p in paths) p.Dispose();
        }
    }

    public void SetLayer(uint layerId, in rs_layer_desc desc)
    {
        var copy = desc;
        copy.struct_size = (uint)sizeof(rs_layer_desc);
        lock (_gate) Check(NativeMethods.rs_layer_set(Handle, layerId, &copy), "rs_layer_set");
    }

    public void SetCamera(in rs_camera_desc desc)
    {
        var copy = desc;
        copy.struct_size = (uint)sizeof(rs_camera_desc);
        lock (_gate) Check(NativeMethods.rs_camera_set(Handle, &copy), "rs_camera_set");
    }

    /// <param name="hdriPath">UTF-8 path or null; overrides desc.hdri_path.</param>
    public void SetEnvironment(in rs_environment_desc desc, string? hdriPath = null,
                               Rhinoscape.Protocol.DocumentLight[]? lights = null)
    {
        var copy = desc;
        copy.struct_size = (uint)sizeof(rs_environment_desc);
        using var hdri = new Utf8(hdriPath);
        copy.hdri_path = hdri.Pointer;
        var native = lights?.Select(rs_light_desc.From).ToArray();
        fixed (rs_light_desc* ptr = native)
        {
            copy.lights = ptr;
            copy.light_count = (uint)(native?.Length ?? 0);
            lock (_gate) Check(NativeMethods.rs_environment_set(Handle, &copy), "rs_environment_set");
        }
    }

    public void Commit(ulong revision) { lock (_gate) Check(NativeMethods.rs_scene_commit(Handle, revision), "rs_scene_commit"); }

    // ---- rendering ----

    public void StartRender(in rs_render_settings settings)
    {
        var copy = settings;
        copy.struct_size = (uint)sizeof(rs_render_settings);
        lock (_gate)
        {
            Check(NativeMethods.rs_render_start(Handle, &copy), "rs_render_start");
        }
    }

    public void CancelRender() { lock (_gate) Check(NativeMethods.rs_render_cancel(Handle), "rs_render_cancel"); }

    /// <summary>Read failures that happen after StartRender returns.</summary>
    public string? GetRenderError()
    {
        _readers.EnterReadLock();
        try
        {
            var handle = Handle;
            var status = rs_render_status.Create();
            Check(NativeMethods.rs_render_get_status(handle, &status), "rs_render_get_status");
            return status.Error;
        }
        finally { _readers.ExitReadLock(); }
    }

    public void SetLook(in rs_look_desc desc)
    {
        var copy = desc;
        copy.struct_size = (uint)sizeof(rs_look_desc);
        lock (_gate) Check(NativeMethods.rs_look_set(Handle, &copy), "rs_look_set");
    }

    // ---- frame readback ----
    // Capacity-checked: size query, read into the buffer's capacity, and if the
    // frame grew in between (RS_ERR_FRAME_SIZE) grow the buffer and retry. No
    // session lock is taken (core.h: reads are concurrency-safe and must not be
    // made under the caller's session lock).

    private const int MaxReadAttempts = 4;

    /// <summary>
    /// Reads the display frame (sRGB RGBA8, premultiplied) into <paramref name="buffer"/>,
    /// growing it as needed; rows are <paramref name="stride"/> bytes apart.
    /// Returns false when no frame exists yet (RS_ERR_NOT_FOUND).
    /// </summary>
    public bool TryReadDisplay(ref byte[]? buffer, out int stride, out rs_frame_info info)
    {
        _readers.EnterReadLock();
        try
        {
            info = default;
            stride = 0;
            for (int attempt = 0; attempt < MaxReadAttempts; attempt++)
            {
                if (!QuerySize(out uint w, out uint h)) return false;
                stride = (int)w * 4;
                int needed = checked(stride * (int)h);
                if (buffer is null || buffer.Length < needed) buffer = GC.AllocateUninitializedArray<byte>(needed, pinned: true);
                uint capH = (uint)(buffer.Length / stride);
                var fi = rs_frame_info.Create();
                RsStatus st;
                fixed (byte* p = buffer) st = NativeMethods.rs_frame_read_display_into(Handle, p, (nuint)stride, w, capH, &fi);
                if (st == RsStatus.NotFound) return false;
                if (st == RsStatus.FrameSize) continue; // frame changed size since the query
                Check(st, "rs_frame_read_display_into");
                info = fi;
                return true;
            }
            throw new CoreException(RsStatus.FrameSize, "rs_frame_read_display_into", "frame size kept changing during readback");
        }
        finally { _readers.ExitReadLock(); }
    }

    /// <summary>Reads the scene-linear RGBA32F frame; <paramref name="strideBytes"/> per row.</summary>
    public bool TryReadLinear(ref float[]? buffer, out int strideBytes, out rs_frame_info info)
    {
        _readers.EnterReadLock();
        try
        {
            info = default;
            strideBytes = 0;
            for (int attempt = 0; attempt < MaxReadAttempts; attempt++)
            {
                if (!QuerySize(out uint w, out uint h)) return false;
                strideBytes = (int)w * 16;
                int needed = checked((int)w * 4 * (int)h);
                if (buffer is null || buffer.Length < needed) buffer = new float[needed];
                uint capH = (uint)(buffer.Length / ((int)w * 4));
                var fi = rs_frame_info.Create();
                RsStatus st;
                fixed (float* p = buffer) st = NativeMethods.rs_frame_read_linear_into(Handle, p, (nuint)strideBytes, w, capH, &fi);
                if (st == RsStatus.NotFound) return false;
                if (st == RsStatus.FrameSize) continue;
                Check(st, "rs_frame_read_linear_into");
                info = fi;
                return true;
            }
            throw new CoreException(RsStatus.FrameSize, "rs_frame_read_linear_into", "frame size kept changing during readback");
        }
        finally { _readers.ExitReadLock(); }
    }

    /// <summary>
    /// Reads an auxiliary pass (1 or 4 float channels). Rows are <paramref name="strideBytes"/>
    /// apart; <paramref name="info"/> gives the pass width/height. False if absent.
    /// </summary>
    public bool TryReadPass(RsPass pass, ref float[]? buffer, out int strideBytes, out uint channels, out rs_frame_info info)
    {
        _readers.EnterReadLock();
        try
        {
            info = default;
            strideBytes = 0;
            channels = 0;
            for (int attempt = 0; attempt < MaxReadAttempts; attempt++)
            {
                if (!QuerySize(out uint w, out uint h)) return false;
                int components = pass is RsPass.Depth or RsPass.Ao or RsPass.ObjectId ? 1 : 4;
                int rowFloats = checked((int)w * components);
                strideBytes = rowFloats * sizeof(float);
                int needed = checked(rowFloats * (int)h);
                if (buffer is null || buffer.Length < needed) buffer = new float[needed];
                uint capH = (uint)(buffer.Length / rowFloats);
                var fi = rs_frame_info.Create();
                uint ch;
                RsStatus st;
                fixed (float* p = buffer) st = NativeMethods.rs_frame_read_pass_into(Handle, pass, p, (nuint)strideBytes, w, capH, &ch, &fi);
                if (st == RsStatus.NotFound) return false;
                if (st == RsStatus.FrameSize) continue;
                Check(st, "rs_frame_read_pass_into");
                channels = ch;
                info = fi;
                return true;
            }
            throw new CoreException(RsStatus.FrameSize, "rs_frame_read_pass_into", "frame size kept changing during readback");
        }
        finally { _readers.ExitReadLock(); }
    }

    /// <summary>Queries the current display frame dimensions without copying pixels. False before the first frame.</summary>
    public bool TryQueryDisplaySize(out uint width, out uint height)
    {
        _readers.EnterReadLock();
        try { return QuerySize(out width, out height); }
        finally { _readers.ExitReadLock(); }
    }

    /// <summary>
    /// Reads the display frame directly into caller-owned memory (e.g. a locked WriteableBitmap)
    /// without an intermediate managed buffer copy. Sets <paramref name="sizeChanged"/> when the
    /// frame grew beyond <paramref name="capacityWidth"/> x <paramref name="capacityHeight"/>.
    /// </summary>
    public bool TryReadDisplayDirect(nint destination, int stride, uint capacityWidth, uint capacityHeight,
                                     out rs_frame_info info, out bool sizeChanged)
    {
        _readers.EnterReadLock();
        try
        {
            info = default;
            sizeChanged = false;
            var fi = rs_frame_info.Create();
            var st = NativeMethods.rs_frame_read_display_into(Handle, (byte*)destination, (nuint)stride,
                                                              capacityWidth, capacityHeight, &fi);
            if (st == RsStatus.NotFound) return false;
            if (st == RsStatus.FrameSize) { sizeChanged = true; return false; }
            Check(st, "rs_frame_read_display_into");
            info = fi;
            return true;
        }
        finally { _readers.ExitReadLock(); }
    }

    /// <summary>Current frame size via a NULL-pixel read (a size query). False before the first frame.</summary>
    private bool QuerySize(out uint width, out uint height)
    {
        var fi = rs_frame_info.Create();
        var st = NativeMethods.rs_frame_read_display_into(Handle, null, 0, 0, 0, &fi);
        width = height = 0;
        if (st == RsStatus.NotFound) return false;
        Check(st, "rs_frame_read_display_into");
        width = Math.Max(fi.width, 1);
        height = Math.Max(fi.height, 1);
        return true;
    }

    // ---- lifetime ----

    public bool IsDisposed => _handle == 0;

    private nint Handle => _handle != 0 ? _handle : throw new ObjectDisposedException(nameof(CoreSession));

    public void Dispose()
    {
        lock (_gate)
        {
            if (_handle == 0) return;
            try { NativeMethods.rs_render_cancel(_handle); } catch { /* best effort */ }
            // After this no callback runs, so no reader can be waiting on the render thread.
            NativeMethods.rs_set_frame_callback(_handle, null, null);
            nint handle;
            _readers.EnterWriteLock(); // waits for in-flight reads; later reads see _handle == 0
            try { handle = _handle; _handle = 0; }
            finally { _readers.ExitWriteLock(); }
            NativeMethods.rs_session_destroy(handle);
        }
        if (_self.IsAllocated) _self.Free();
        FrameAvailable = null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnFrame(void* user, rs_frame_info* info)
    {
        try
        {
            if (user == null || info == null) return;
            var handle = GCHandle.FromIntPtr((nint)user);
            if (handle.Target is not CoreSession session) return;
            var copy = *info;
            // Only the tiny frame lock here: the render thread must never block on a lock a
            // caller may hold while waiting for that same render thread.
            lock (session._frameLock)
            {
                session._latest = copy;
            }
            Interlocked.Increment(ref session._frameCounter);
            session.FrameAvailable?.Invoke(copy);
        }
        catch
        {
            // Never let an exception unwind into native code.
        }
    }

    // ---- helpers ----

    internal static void Check(RsStatus status, string function)
    {
        if (status == RsStatus.Ok) return;
        throw new CoreException(status, function, LastError());
    }

    public static string LastError() => NativeString.FromPointer(NativeMethods.rs_last_error());

    /// <summary>Owns a NUL-terminated UTF-8 copy of a managed string for the duration of one call.</summary>
    private readonly struct Utf8 : IDisposable
    {
        public readonly byte* Pointer;
        public Utf8(string? s) => Pointer = s is null ? null : (byte*)Marshal.StringToCoTaskMemUTF8(s);
        public void Dispose() { if (Pointer != null) Marshal.FreeCoTaskMem((nint)Pointer); }
    }
}
