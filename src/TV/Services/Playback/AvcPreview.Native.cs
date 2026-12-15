using System.Runtime.InteropServices;

namespace TV.Services.Playback;

internal sealed partial class AvcPreview
{
    // Subset of the Windows SDK's mfobjects.h and mftransform.h. The unused
    // slots keep the IUnknown ABI order, including IMFSample's attributes.
    private static readonly Guid DecoderId = new("62ce7e72-4c71-4d20-b15d-452831a87d9d");
    private static readonly Guid Major = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid Size = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid Video = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid Avc = new("34363248-0000-0010-8000-00aa00389b71");
    private static readonly Guid Nv12 = new("3231564e-0000-0010-8000-00aa00389b71");
    private static readonly Guid Threads = new("9561c3e8-ea9e-4435-9b1e-a93e691894d8");
    private static readonly Guid MaxWidth = new("5ae557b8-77af-41f5-9fa6-4db2fe1d4bca");
    private static readonly Guid MaxHeight = new("7262a16a-d2dc-4e75-9ba8-65c0c6d32b13");

    private static readonly Guid GeometricAperture = new("66758743-7e5f-400d-980a-aa8596c85696");
    private static readonly Guid DisplayAperture = new("d7388766-18fe-48c6-a177-ee894867c8c4");
    private static readonly Guid Matrix = new("3e23d450-2c75-4d25-a00e-b91670d12327");
    private static readonly Guid Range = new("c21b8ee5-b956-4071-8daf-325edfacab11");
    private static readonly Guid Stride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoArea
    {
        internal int OffsetX, OffsetY, Width, Height;
    }

    [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void MFStartup(int version, int flags);
    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFShutdown();
    [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void MFCreateSample(out ISample sample);
    [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void MFCreateMemoryBuffer(int length, out IBuffer buffer);
    [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void MFCreateMediaType(out IMediaType type);

    [StructLayout(LayoutKind.Sequential)]
    private struct StreamInfo { internal int Flags, Size, Alignment; }
    [StructLayout(LayoutKind.Sequential)]
    private struct OutputBuffer
    {
        internal int Id;
        internal nint Sample;
        internal int Status;
        internal nint Events;
    }

    [ComImport, Guid("bf94c121-5b05-4e6f-8000-ba598961414d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITransform
    {
        void GetStreamLimits(); void GetStreamCount(); void GetStreamIDs(); void GetInputStreamInfo();
        void GetOutputStreamInfo(int id, out StreamInfo info);
        void GetAttributes(out IAttributes attributes);
        void GetInputStreamAttributes(); void GetOutputStreamAttributes(); void DeleteInputStream();
        void AddInputStreams(); void GetInputAvailableType();
        void GetOutputAvailableType(int id, int index, out IMediaType type);
        void SetInputType(int id, IMediaType type, int flags);
        void SetOutputType(int id, IMediaType type, int flags);
        void GetInputCurrentType(); void GetOutputCurrentType(); void GetInputStatus();
        void GetOutputStatus(); void SetOutputBounds(); void ProcessEvent();
        void ProcessMessage(int message, nint value);
        void ProcessInput(int id, ISample input, int flags);
        [PreserveSig] int ProcessOutput(int flags, int count, ref OutputBuffer buffer, out int status);
    }

    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMediaType { }

    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAttributes
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare();
        [PreserveSig] int GetUINT32(in Guid key, out int value);
        void GetUINT64(in Guid key, out ulong value);
        void GetDouble();
        void GetGUID(in Guid key, out Guid value);
        void GetStringLength(); void GetString(); void GetAllocatedString(); void GetBlobSize();
        [PreserveSig] int GetBlob(in Guid key, out VideoArea area, int capacity, out int used);
        void GetAllocatedBlob(); void GetUnknown(); void SetItem(); void DeleteItem(); void DeleteAllItems();
        void SetUINT32(in Guid key, int value);
        void SetUINT64(); void SetDouble();
        void SetGUID(in Guid key, in Guid value);
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISample
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare();
        void GetUINT32(); void GetUINT64(); void GetDouble(); void GetGUID();
        void GetStringLength(); void GetString(); void GetAllocatedString(); void GetBlobSize(); void GetBlob();
        void GetAllocatedBlob(); void GetUnknown(); void SetItem(); void DeleteItem(); void DeleteAllItems();
        void SetUINT32(); void SetUINT64(); void SetDouble(); void SetGUID(); void SetString(); void SetBlob();
        void SetUnknown(); void LockStore(); void UnlockStore(); void GetCount(); void GetItemByIndex(); void CopyAllItems();
        void GetSampleFlags(); void SetSampleFlags();
        void GetSampleTime(out long timestamp);
        void SetSampleTime(long timestamp);
        void GetSampleDuration(); void SetSampleDuration();
        void GetBufferCount(); void GetBufferByIndex();
        void ConvertToContiguousBuffer(out IBuffer buffer);
        void AddBuffer(IBuffer buffer);
    }

    [ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IBuffer
    {
        void Lock(out nint data, out int capacity, out int used);
        void Unlock();
        void GetCurrentLength();
        void SetCurrentLength(int length);
    }
}
