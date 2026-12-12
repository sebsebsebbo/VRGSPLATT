// VRGSPLATT: MP4 export with Windows Media Foundation (H.264), in place of piping frames to ffmpeg.exe. Built into
// Windows (no download, no GPL encoder); uses the GPU's hardware encoder when there is one, else Microsoft's software
// H.264 encoder. The page renders each frame and POSTs it as raw RGB24 to /video/frame (unchanged); each frame is
// converted to top-down BGRA (MFVideoFormat_RGB32) and written at frame / fps. The macOS app does the same with
// AVFoundation (desktop/VRGSplattMac/VRGSplattMac/VideoWriter.swift).
// All Media Foundation calls run on one MTA worker thread: the sink writer is not safe to call from the UI's STA.
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace VRGSplattWindows;

sealed class MfVideoWriter
{
    public string Path { get; }
    readonly int width, height, fps;
    readonly BlockingCollection<Action> work = new();
    readonly Thread thread;
    IMFSinkWriter? writer;
    int stream;
    long frame;
    bool done;

    MfVideoWriter(string path, int width, int height, int fps)
    {
        Path = path; this.width = width; this.height = height; this.fps = fps;
        thread = new Thread(() => { foreach (var a in work.GetConsumingEnumerable()) a(); }) { IsBackground = true, Name = "MP4 encoder" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    Task<T> Run<T>(Func<T> f)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try { work.Add(() => { try { tcs.SetResult(f()); } catch (Exception ex) { tcs.SetException(ex); } }); }
        catch (InvalidOperationException) { tcs.SetException(new InvalidOperationException("The video encoder has stopped.")); }
        return tcs.Task;
    }

    /// Opens the file and the encoder (the GPU's first, then Windows' software encoder). Throws if neither works.
    public static MfVideoWriter Create(string path, int width, int height, int fps)
    {
        if (width <= 0 || height <= 0 || width % 2 != 0 || height % 2 != 0 || fps <= 0)
            throw new ArgumentException($"Unsupported video size {width}×{height} at {fps} fps.");
        var w = new MfVideoWriter(path, width, height, fps);
        try
        {
            w.Run(() =>
            {
                Check(MF.MFStartup(MF.Version, 0));
                try { w.Open(hardware: true); }
                catch (Exception) { w.Release(); TryDelete(path); w.Open(hardware: false); }
                return true;
            }).GetAwaiter().GetResult();
            return w;
        }
        catch { w.Stop(); throw; }
    }

    void Open(bool hardware)
    {
        TryDelete(Path);
        Check(MF.MFCreateAttributes(out var attrs, 2));
        try
        {
            attrs.SetUINT32(MF.READWRITE_ENABLE_HARDWARE_TRANSFORMS, hardware ? 1 : 0);
            Check(MF.MFCreateSinkWriterFromURL(Path, IntPtr.Zero, attrs, out var sw));
            writer = sw;
        }
        finally { Marshal.ReleaseComObject(attrs); }

        // output: H.264 High, about 0.25 bits per pixel per frame (close to the old libx264 CRF 17)
        long bitrate = Math.Clamp((long)width * height * fps / 4, 4_000_000, uint.MaxValue);
        Check(MF.MFCreateMediaType(out var outType));
        try
        {
            outType.SetGUID(MF.MT_MAJOR_TYPE, MF.MediaType_Video);
            outType.SetGUID(MF.MT_SUBTYPE, MF.VideoFormat_H264);
            outType.SetUINT32(MF.MT_AVG_BITRATE, (int)(uint)bitrate);
            outType.SetUINT32(MF.MT_INTERLACE_MODE, MF.VideoInterlace_Progressive);
            outType.SetUINT64(MF.MT_FRAME_SIZE, Pack(width, height));
            outType.SetUINT64(MF.MT_FRAME_RATE, Pack(fps, 1));
            outType.SetUINT64(MF.MT_PIXEL_ASPECT_RATIO, Pack(1, 1));
            outType.SetUINT32(MF.MT_MPEG2_PROFILE, MF.H264Profile_High);
            writer!.AddStream(outType, out stream);
        }
        finally { Marshal.ReleaseComObject(outType); }

        // input: top-down BGRA (a positive default stride means top-down for RGB formats)
        Check(MF.MFCreateMediaType(out var inType));
        try
        {
            inType.SetGUID(MF.MT_MAJOR_TYPE, MF.MediaType_Video);
            inType.SetGUID(MF.MT_SUBTYPE, MF.VideoFormat_RGB32);
            inType.SetUINT32(MF.MT_INTERLACE_MODE, MF.VideoInterlace_Progressive);
            inType.SetUINT64(MF.MT_FRAME_SIZE, Pack(width, height));
            inType.SetUINT64(MF.MT_FRAME_RATE, Pack(fps, 1));
            inType.SetUINT64(MF.MT_PIXEL_ASPECT_RATIO, Pack(1, 1));
            inType.SetUINT32(MF.MT_DEFAULT_STRIDE, width * 4);
            writer!.SetInputMediaType(stream, inType, null);
        }
        finally { Marshal.ReleaseComObject(inType); }
        writer!.BeginWriting();
    }

    /// Appends one top-to-bottom RGB24 frame (width × height × 3 bytes).
    public Task AppendAsync(byte[] rgb, int length) => Run(() =>
    {
        if (done || writer == null) throw new InvalidOperationException("The video file is no longer open.");
        if (length != width * height * 3) throw new ArgumentException($"A frame had {length} bytes, expected {width * height * 3}.");
        int size = width * height * 4;
        Check(MF.MFCreateMemoryBuffer(size, out var buffer));
        try
        {
            buffer.Lock(out var dst, out _, out _);
            try { unsafe { ToBgra(rgb, (byte*)dst, width, height); } }
            finally { buffer.Unlock(); }
            buffer.SetCurrentLength(size);
            Check(MF.MFCreateSample(out var sample));
            try
            {
                sample.AddBuffer(buffer);
                long t0 = frame * 10_000_000L / fps, t1 = (frame + 1) * 10_000_000L / fps;   // 100 ns units
                sample.SetSampleTime(t0);
                sample.SetSampleDuration(t1 - t0);
                writer.WriteSample(stream, sample);
            }
            finally { Marshal.ReleaseComObject(sample); }
        }
        finally { Marshal.ReleaseComObject(buffer); }
        frame++;
        return true;
    });

    static unsafe void ToBgra(byte[] rgb, byte* dst, int w, int h)
    {
        fixed (byte* src0 = rgb)
        {
            byte* s = src0, d = dst;
            for (int i = 0, n = w * h; i < n; i++, s += 3, d += 4) { d[0] = s[2]; d[1] = s[1]; d[2] = s[0]; d[3] = 255; }
        }
    }

    /// Writes the MP4's index and closes the file. Throws with the reason if it could not be finished.
    public Task FinishAsync() => Run(() =>
    {
        try
        {
            if (frame == 0) throw new InvalidOperationException("No frames were rendered.");
            writer!.Finalize_();
            return true;
        }
        finally { done = true; Release(); MF.MFShutdown(); }
    }).ContinueWith(t => { Stop(); if (t.IsFaulted) { TryDelete(Path); throw t.Exception!.InnerException!; } });

    /// Stops without finishing and deletes the partial file.
    public void Cancel()
    {
        Run(() => { done = true; Release(); MF.MFShutdown(); return true; })
            .ContinueWith(_ => { Stop(); TryDelete(Path); });
    }

    void Release()
    {
        if (writer != null) { try { Marshal.ReleaseComObject(writer); } catch { } writer = null; }
    }

    void Stop() { try { work.CompleteAdding(); } catch { } }

    static long Pack(int hi, int lo) => ((long)hi << 32) | (uint)lo;
    static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }
    static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }

    // ------------------------------------------------------------------ Media Foundation interop (the parts used here)
    static class MF
    {
        public const int Version = 0x00020070;   // MF_VERSION (MF_SDK_VERSION 0x0002 << 16 | MF_API_VERSION 0x0070)
        public const int VideoInterlace_Progressive = 2;
        public const int H264Profile_High = 100;  // eAVEncH264VProfile_High

        public static readonly Guid MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        public static readonly Guid MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        public static readonly Guid MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
        public static readonly Guid MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
        public static readonly Guid MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
        public static readonly Guid MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
        public static readonly Guid MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
        public static readonly Guid MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
        public static readonly Guid MT_MPEG2_PROFILE = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
        public static readonly Guid READWRITE_ENABLE_HARDWARE_TRANSFORMS = new("a634a91c-822b-41b9-a494-4de4643612b0");
        public static readonly Guid MediaType_Video = new("73646976-0000-0010-8000-00aa00389b71");   // 'vids'
        public static readonly Guid VideoFormat_H264 = new("34363248-0000-0010-8000-00aa00389b71");  // 'H264'
        public static readonly Guid VideoFormat_RGB32 = new("00000016-0000-0010-8000-00aa00389b71"); // D3DFMT_X8R8G8B8

        [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFStartup(int version, int flags);
        [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFShutdown();
        [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFCreateAttributes(out IMFAttributes attributes, int initialSize);
        [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFCreateMediaType(out IMFMediaType type);
        [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFCreateSample(out IMFSample sample);
        [DllImport("mfplat.dll", ExactSpelling = true)] public static extern int MFCreateMemoryBuffer(int maxLength, out IMFMediaBuffer buffer);
        [DllImport("mfreadwrite.dll", ExactSpelling = true)]
        public static extern int MFCreateSinkWriterFromURL([MarshalAs(UnmanagedType.LPWStr)] string url, IntPtr byteStream,
                                                           IMFAttributes? attributes, out IMFSinkWriter writer);
    }

    // COM interfaces, in vtable order. IMFAttributes has 30 methods; only SetUINT32 (19), SetUINT64 (20) and SetGUID (22)
    // are called, the others hold their vtable slots. IMFMediaType and IMFSample repeat them (C# COM interfaces don't inherit
    // vtables) and declare only as far as the methods used.
    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFAttributes
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare(); void GetUINT32(); void GetUINT64(); void GetDouble();
        void GetGUID(); void GetStringLength(); void GetString(); void GetAllocatedString(); void GetBlobSize(); void GetBlob();
        void GetAllocatedBlob(); void GetUnknown(); void SetItem(); void DeleteItem(); void DeleteAllItems();
        void SetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid key, int value);
        void SetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid key, long value);
        void SetDouble();
        void SetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid key, [In, MarshalAs(UnmanagedType.LPStruct)] Guid value);
        void SetString(); void SetBlob(); void SetUnknown(); void LockStore(); void UnlockStore(); void GetCount(); void GetItemByIndex(); void CopyAllItems();
    }

    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFMediaType
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare(); void GetUINT32(); void GetUINT64(); void GetDouble();
        void GetGUID(); void GetStringLength(); void GetString(); void GetAllocatedString(); void GetBlobSize(); void GetBlob();
        void GetAllocatedBlob(); void GetUnknown(); void SetItem(); void DeleteItem(); void DeleteAllItems();
        void SetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid key, int value);
        void SetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid key, long value);
        void SetDouble();
        void SetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid key, [In, MarshalAs(UnmanagedType.LPStruct)] Guid value);
        void SetString(); void SetBlob(); void SetUnknown(); void LockStore(); void UnlockStore(); void GetCount(); void GetItemByIndex(); void CopyAllItems();
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFSample
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare(); void GetUINT32(); void GetUINT64(); void GetDouble();
        void GetGUID(); void GetStringLength(); void GetString(); void GetAllocatedString(); void GetBlobSize(); void GetBlob();
        void GetAllocatedBlob(); void GetUnknown(); void SetItem(); void DeleteItem(); void DeleteAllItems();
        void SetUINT32(); void SetUINT64(); void SetDouble(); void SetGUID();
        void SetString(); void SetBlob(); void SetUnknown(); void LockStore(); void UnlockStore(); void GetCount(); void GetItemByIndex(); void CopyAllItems();
        void GetSampleFlags(); void SetSampleFlags(); void GetSampleTime();
        void SetSampleTime(long time);
        void GetSampleDuration();
        void SetSampleDuration(long duration);
        void GetBufferCount(); void GetBufferByIndex(); void ConvertToContiguousBuffer();
        void AddBuffer(IMFMediaBuffer buffer);
    }

    [ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFMediaBuffer
    {
        void Lock(out IntPtr buffer, out int maxLength, out int currentLength);
        void Unlock();
        void GetCurrentLength(out int length);
        void SetCurrentLength(int length);
        void GetMaxLength(out int length);
    }

    [ComImport, Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFSinkWriter
    {
        void AddStream(IMFMediaType targetType, out int streamIndex);
        void SetInputMediaType(int streamIndex, IMFMediaType inputType, IMFAttributes? encodingParameters);
        void BeginWriting();
        void WriteSample(int streamIndex, IMFSample sample);
        void SendStreamTick(); void PlaceMarker(); void NotifyEndOfSegment(); void Flush();
        void Finalize_();   // IMFSinkWriter::Finalize (renamed: Finalize is reserved for destructors in C#)
    }
}
