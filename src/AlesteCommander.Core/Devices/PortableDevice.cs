using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace AlesteCommander.Core.Devices;

/// <summary>
/// A phone or camera through the interface of Windows for them (Windows Portable Devices). The one of the shell can do the same, but it copies on its own, with windows of its own,
/// and gives no data that could be counted, paused or compared.
/// </summary>
internal sealed class PortableDevice : IDeviceConnection
{
    private const string Root = "DEVICE";
    /// <summary>The driver adds the answers of the protocol to this one, such as 2009 for an unknown id.</summary>
    private const int Mtp = unchecked((int)0x80040000);
    private const int NotFound = unchecked((int)0x80070490), NoFile = unchecked((int)0x80070002);
    private static readonly Guid Properties = new("EF6B490D-5CD8-437A-AFFC-DA8B60EE4A3C"), Client = new("204D9F0C-2292-4080-9F42-40664E70F859"), DeviceProperties = new("26D4979A-E643-4626-9E2B-736DC0C92FDC"),
        Storage = new("01A3057A-74D6-4E80-BEA7-DC4C212CE50A"), DirectoryType = new("27E2E392-A111-48E0-AB0C-E17705A05F85"), PartOfDevice = new("99ED0160-17FF-4C44-9D98-1D7A6F941921"), Storages = new("23F05BBC-15DE-4C2A-A55B-A9AF5CE412EF"),
        FileType = new("0085E0A6-8D34-45D7-BC5C-447E59C73D48"), PropertiesOnly = new("30010000-AE6C-4804-98BA-C57B46965FE7"), AnyFormat = new("30000000-AE6C-4804-98BA-C57B46965FE7");
    private static readonly PropertyKey Parent = new(Properties, 3), ObjectName = new(Properties, 4), Format = new(Properties, 6), ContentType = new(Properties, 7), Category = new(new Guid("8F052D93-ABCA-4FC5-A5AC-B01DF4DBE598"), 2), Hidden = new(Properties, 9),
        Size = new(Properties, 11), FileName = new(Properties, 12), Modified = new(Properties, 19), CanDelete = new(Properties, 26), Contents = new(new Guid("E81E79BE-34F0-41BF-B53F-F1A06AE87842"), 0),
        DeviceModel = new(DeviceProperties, 8), SerialNumber = new(DeviceProperties, 9), DeviceName = new(DeviceProperties, 12), Free = new(Storage, 5);

    private readonly IPortableDevice _device;
    private readonly IPortableDeviceContent _content;
    private readonly IPortableDeviceProperties _properties;
    private readonly IPortableDeviceKeyCollection _wanted;
    private readonly CancellationTokenRegistration _cancel;
    private readonly CancellationToken _ct;
    private readonly string _address;
    private readonly Timer _watch;
    /// <summary>When the call has begun that is running now, or 0, and how many milliseconds it may take.</summary>
    private long _since, _limit;
    private readonly Lock _closing = new();
    private bool _isClosed;
    private volatile bool _isSilent;

    /// <summary>For one call. Data go in small pieces, so none of them takes long.</summary>
    internal static TimeSpan Patience { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>For what is done at the end, whether the device answers or not.</summary>
    private static readonly TimeSpan LastPatience = TimeSpan.FromSeconds(5);

    /// <summary>When a device has last sent or taken data, over any connection.</summary>
    private static readonly ConcurrentDictionary<string, long> LastData = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="address">The path that Windows has given to the device, such as \\?\usb#vid_18d1…</param>
    /// <param name="ct">Also ends a call that the device does not answer.</param>
    public PortableDevice(string address, CancellationToken ct = default)
    {
        (_address, _ct) = (address, ct);
        ct.ThrowIfCancellationRequested();
        _watch = new Timer(_ => Watch());
        _device = (IPortableDevice)new PortableDeviceFtm();
        try
        {
            var client = NewValues();
            client.SetStringValue(new PropertyKey(Client, 2), "Aleste Commander");
            client.SetUnsignedIntegerValue(new PropertyKey(Client, 3), 1);
            client.SetUnsignedIntegerValue(new PropertyKey(Client, 4), 0);
            client.SetUnsignedIntegerValue(new PropertyKey(Client, 5), 0);
            const int impersonation = 2 << 16; // as in the examples of Microsoft: some drivers refuse writing without it
            client.SetUnsignedIntegerValue(new PropertyKey(Client, 8), impersonation);
            // Not on the thread that cancels, because that is the one of the window, and even this can take long.
            _cancel = ct.UnsafeRegister(static device => ThreadPool.UnsafeQueueUserWorkItem(static d => d.Stop(), (PortableDevice)device!, preferLocal: false), this);
            Begin(Patience);
            _device.Open(address, client);
            Release(client);
            _content = _device.Content();
            _properties = _content.Properties();
            _wanted = (IPortableDeviceKeyCollection)new PortableDeviceKeyCollection();
            foreach (PropertyKey key in new[] { ObjectName, ContentType, Category, Hidden, Size, FileName, Modified, CanDelete }) _wanted.Add(key);
            End();
        }
        catch (Exception e)
        {
            Dispose();
            throw Translated(e);
        }
    }

    private void Begin(TimeSpan patience)
    {
        Interlocked.Exchange(ref _limit, (long)patience.TotalMilliseconds);
        Interlocked.Exchange(ref _since, Environment.TickCount64);
        _watch.Change(patience, Timeout.InfiniteTimeSpan);
    }

    private void End()
    {
        Interlocked.Exchange(ref _since, 0);
        _watch.Change(Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Ends a call that takes too long. A device does one thing after the other, so while it sends or takes a large file it is not silent, but has no time for this call.</summary>
    private void Watch()
    {
        long since = Interlocked.Read(ref _since);
        if (since == 0) return;
        long left = Math.Max(since, LastData.GetValueOrDefault(_address)) + Interlocked.Read(ref _limit) - Environment.TickCount64;
        if (left > 0)
        {
            try { _watch.Change(left, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
            return;
        }
        _isSilent = true;
        Stop();
    }

    /// <summary>Ends the call that another thread is waiting for.</summary>
    private void Stop()
    {
        lock (_closing)
        {
            if (_isClosed) return;
            try { _device.Cancel(); }
            catch (Exception e) when (IsOfDevice(e)) { }
        }
    }

    public string? Name => About(DeviceName) ?? About(DeviceModel);
    public string? Serial => About(SerialNumber);

    private string? About(PropertyKey key) => Call(() =>
    {
        var keys = (IPortableDeviceKeyCollection)new PortableDeviceKeyCollection();
        keys.Add(key);
        var values = _properties.GetValues(Root, keys);
        try { return Text(values, key); }
        finally { Release(values); Release(keys); }
    });

    public IEnumerable<DeviceEntry> List(string? directory)
    {
        IEnumPortableDeviceObjectIDs all = Call(() => _content.EnumObjects(0, directory ?? Root, null));
        try
        {
            var ids = new nint[64];
            while (true)
            {
                int count = Call(() => { int hr = all.Next(ids.Length, ids, out int fetched); Marshal.ThrowExceptionForHR(hr); return fetched; });
                if (count == 0) yield break;
                var names = new string[count];
                for (int i = 0; i < count; i++) { names[i] = Marshal.PtrToStringUni(ids[i])!; Marshal.FreeCoTaskMem(ids[i]); }
                // Beside its storages a camera can name other parts of itself.
                foreach (string id in names)
                    if (Get(id) is { } entry && (directory is not null || entry.IsDirectory)) yield return entry;
            }
        }
        finally { Release(all); }
    }

    public DeviceEntry? Get(string id)
    {
        IPortableDeviceValues? values = Call(() =>
        {
            try { return _properties.GetValues(id, _wanted); }
            catch (Exception e) when (e.HResult is NotFound or NoFile or (Mtp | 0x2009)) { return null; }
        });
        if (values is null) return null;
        try
        {
            Guid type = GuidOf(values, ContentType);
            bool isStorage = type == PartOfDevice && GuidOf(values, Category) == Storages, isDirectory = type == DirectoryType || isStorage;
            return new DeviceEntry(id, Text(values, FileName) ?? Text(values, ObjectName) ?? id, isDirectory, !isDirectory && values.GetUnsignedLargeIntegerValue(Size, out ulong size) == 0 ? (long)size : 0,
                Time(values), values.GetBoolValue(Hidden, out bool hidden) == 0 && hidden, !isStorage && values.GetBoolValue(CanDelete, out bool can) == 0 && !can);
        }
        finally { Release(values); }

        static Guid GuidOf(IPortableDeviceValues values, PropertyKey key) => values.GetGuidValue(key, out Guid guid) == 0 ? guid : default;
    }

    public Stream Read(string file) => Call(() =>
    {
        IPortableDeviceResources resources = _content.Transfer();
        try
        {
            int best = 0;
            const int read = 0;
            return new Data(this, resources.GetStream(file, Contents, read, ref best), best);
        }
        finally { Release(resources); }
    });

    public string Write(string directory, string name, long size, DateTime? modifiedUtc, Func<byte[], int> read)
    {
        IPortableDeviceValues values = Describe(directory, name, FileType, AnyFormat);
        IStream? data = null;
        try
        {
            int best = 0;
            data = Call(() =>
            {
                values.SetUnsignedLargeIntegerValue(Size, (ulong)size);
                if (modifiedUtc is { } modified) values.SetValue(Modified, new PropVariant { Type = PropVariant.Date, Value = BitConverter.DoubleToInt64Bits(modified.ToLocalTime().ToOADate()) });
                _content.CreateObjectWithPropertiesAndData(values, out IStream stream, ref best, 0);
                return stream;
            });
            byte[] buffer = new byte[Math.Clamp(best, 1 << 16, 1 << 20)];
            for (int count; (count = read(buffer)) > 0;)
            {
                Call(() => { data.Write(buffer, count, 0); return 0; });
                LastData[_address] = Environment.TickCount64;
            }
            return Call(() =>
            {
                data.Commit(0);
                return ((IPortableDeviceDataStream)data).GetObjectID();
            });
        }
        catch (Exception)
        {
            if (data is IPortableDeviceDataStream unfinished)
            {
                Begin(LastPatience); // also when the token is cancelled
                try { unfinished.Cancel(); }
                catch (Exception e) when (IsOfDevice(e)) { }
                finally { End(); }
            }
            throw;
        }
        finally { Release(data); Release(values); }
    }

    public string MakeDirectory(string directory, string name)
    {
        IPortableDeviceValues values = Describe(directory, name, DirectoryType, PropertiesOnly);
        try { return Call(() => _content.CreateObjectWithPropertiesOnly(values)); }
        finally { Release(values); }
    }

    private static IPortableDeviceValues Describe(string directory, string name, Guid type, Guid format)
    {
        IPortableDeviceValues values = NewValues();
        values.SetStringValue(Parent, directory);
        values.SetStringValue(ObjectName, name);
        values.SetStringValue(FileName, name);
        values.SetGuidValue(ContentType, type);
        values.SetGuidValue(Format, format);
        return values;
    }

    public void Rename(string id, string name)
    {
        IPortableDeviceValues values = NewValues();
        try
        {
            Call(() =>
            {
                values.SetStringValue(FileName, name);
                IPortableDeviceValues results = _properties.SetValues(id, values);
                int refused = results.GetErrorValue(FileName, out int error) == 0 ? error : 0;
                Release(results);
                Marshal.ThrowExceptionForHR(refused);
                return 0;
            });
        }
        finally { Release(values); }
    }

    public void Delete(string id)
    {
        var ids = (IPortableDevicePropVariantCollection)new PortableDevicePropVariantCollection();
        nint text = Marshal.StringToCoTaskMemUni(id);
        try
        {
            Call(() =>
            {
                ids.Add(new PropVariant { Type = PropVariant.Text, Value = text });
                const int notRecursive = 0;
                Marshal.ThrowExceptionForHR(_content.Delete(notRecursive, ids, out IPortableDevicePropVariantCollection? results));
                if (results is null) return 0;
                // "Not all of them" is no error for the call as a whole.
                PropVariant result = default;
                int count = 0;
                results.GetCount(ref count);
                if (count > 0) results.GetAt(0, ref result);
                Release(results);
                Marshal.ThrowExceptionForHR(result.Type == PropVariant.Error ? (int)result.Value : 0);
                return 0;
            });
        }
        finally { Marshal.FreeCoTaskMem(text); Release(ids); }
    }

    public long? FreeSpace(string storage) => Call(() =>
    {
        var keys = (IPortableDeviceKeyCollection)new PortableDeviceKeyCollection();
        keys.Add(Free);
        var values = _properties.GetValues(storage, keys);
        try { return values.GetUnsignedLargeIntegerValue(Free, out ulong free) == 0 ? (long?)free : null; }
        finally { Release(values); Release(keys); }
    });

    public void Dispose()
    {
        _cancel.Dispose();
        Interlocked.Exchange(ref _since, 0);
        _watch.Dispose();
        Release(_wanted);
        Release(_properties);
        Release(_content);
        if (_device is null) return;
        // Nothing ends this call when the device hangs, so it has a thread of its own, which is left alone after a while.
        var closing = new Thread(() =>
        {
            lock (_closing) _isClosed = true;
            try { _device.Close(); }
            catch (Exception e) when (IsOfDevice(e)) { }
            Release(_device);
        }) { IsBackground = true, Name = "closing a device" };
        closing.Start();
        closing.Join(LastPatience);
    }

    private static IPortableDeviceValues NewValues() => (IPortableDeviceValues)new PortableDeviceValues();

    private static void Release(object? com)
    {
        if (com is not null) Marshal.ReleaseComObject(com);
    }

    private static string? Text(IPortableDeviceValues values, PropertyKey key)
    {
        if (values.GetStringValue(key, out nint text) != 0) return null;
        string? result = Marshal.PtrToStringUni(text);
        Marshal.FreeCoTaskMem(text);
        return string.IsNullOrWhiteSpace(result) ? null : result;
    }

    /// <summary>Devices tell the time of their own clock on the wall, which is taken for that of this PC.</summary>
    private static DateTime? Time(IPortableDeviceValues values)
    {
        if (values.GetValue(Modified, out PropVariant value) != 0) return null;
        double days = BitConverter.Int64BitsToDouble(value.Value);
        if (value.Type != PropVariant.Date || days is not (> 1 and < 2958465)) { if (value.Type != PropVariant.Date) PropVariantClear(ref value); return null; }
        return DateTime.SpecifyKind(DateTime.FromOADate(days), DateTimeKind.Local).ToUniversalTime();
    }

    private T Call<T>(Func<T> action)
    {
        _ct.ThrowIfCancellationRequested();
        Begin(Patience);
        try { return action(); }
        catch (Exception e) when (IsOfDevice(e)) { throw Translated(e); }
        finally { End(); }
    }

    /// <summary>.NET gives some numbers exceptions of its own, and all of them come from the device here.</summary>
    private static bool IsOfDevice(Exception e) => e is not (OperationCanceledException or OutOfMemoryException);

    private Exception Translated(Exception e)
    {
        if (e is OperationCanceledException || _ct.IsCancellationRequested) return new OperationCanceledException(null, e, _ct);
        if (_isSilent) return new IOException("The device has not answered for a minute. If it is not busy with something else, unlock it, or connect it again.", e);
        const int accessDenied = unchecked((int)0x80070005), notConnected = unchecked((int)0x8007048F), noDevice = unchecked((int)0x80070037), gone = unchecked((int)0x800701B1), notReady = unchecked((int)0x80070015),
            removed = unchecked((int)0x80070651), hung = unchecked((int)0x802A0006), busy = unchecked((int)0x800700AA), failed = unchecked((int)0x8007001F), full = unchecked((int)0x80070070);
        string text = e.HResult switch
        {
            accessDenied or (Mtp | 0x200F) => "The device refuses this. On a phone, unlock it and choose \"File transfer\" as the use of the USB cable.",
            notConnected or noDevice or gone or notReady or removed or hung or failed or (Mtp | 0x2003) or (Mtp | 0x2013) => "The device does not answer any more. Unlock it, or connect it again.",
            busy or (Mtp | 0x2019) => "The device is busy with something else.",
            NotFound or NoFile or (Mtp | 0x2009) => "This is not on the device any more.",
            full or (Mtp | 0x200C) => "There is not enough room on the device.",
            (Mtp | 0x200D) or (Mtp | 0x200E) => "This is write protected on the device.",
            (Mtp | 0x2005) => "The device cannot do this.",
            _ => $"The device reports an error: {e.Message.TrimEnd('.', ' ')} (0x{e.HResult:X8}).",
        };
        return new IOException(text, e);
    }

    /// <summary>The data of one file.</summary>
    private sealed class Data(PortableDevice owner, IStream stream, int best) : Stream
    {
        private byte[]? _own;

        /// <summary>The device sends its data in pieces of this size, and smaller ones cost as much time.</summary>
        public override unsafe int Read(byte[] buffer, int offset, int count)
        {
            int read = 0;
            count = best > 0 ? Math.Min(count, best) : count;
            byte[] target = offset == 0 ? buffer : _own ??= new byte[count];
            count = Math.Min(count, target.Length);
            owner.Call(() => { int done = 0; stream.Read(target, count, (nint)(&done)); read = done; return 0; });
            LastData[owner._address] = Environment.TickCount64;
            if (offset != 0) Buffer.BlockCopy(target, 0, buffer, offset, read);
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Release(stream);
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ---------------------------------------------------------------- the interfaces, as in PortableDeviceApi.h and PortableDeviceTypes.h

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private readonly struct PropertyKey(Guid set, int id)
    {
        public readonly Guid Set = set;
        public readonly int Id = id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public const ushort Date = 7, Error = 10, Text = 31;
        public ushort Type;
        private readonly ushort _a, _b, _c;
        public long Value;
        private readonly nint _more;
    }

    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);

    [ComImport, Guid("f7c0039a-4762-488a-b4b3-760ef9a1ba9b")] private class PortableDeviceFtm;
    [ComImport, Guid("0c15d503-d017-47ce-9016-7b3f978721cc")] private class PortableDeviceValues;
    [ComImport, Guid("de2d022d-2480-43be-97f0-d1fa2cf98f4f")] private class PortableDeviceKeyCollection;
    [ComImport, Guid("08a99e2f-6d6d-4b80-af5a-baf2bcbe4cb9")] private class PortableDevicePropVariantCollection;

    [ComImport, Guid("625e2df8-6392-4cf0-9ad1-3cfa5f17775c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPortableDevice
    {
        void Open([MarshalAs(UnmanagedType.LPWStr)] string id, IPortableDeviceValues client);
        void SendCommand();
        IPortableDeviceContent Content();
        void Capabilities();
        void Cancel();
        void Close();
    }

    [ComImport, Guid("6a96ed84-7c73-4480-9938-bf5af477d426"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPortableDeviceContent
    {
        IEnumPortableDeviceObjectIDs EnumObjects(int flags, [MarshalAs(UnmanagedType.LPWStr)] string parent, IPortableDeviceValues? filter);
        IPortableDeviceProperties Properties();
        IPortableDeviceResources Transfer();
        [return: MarshalAs(UnmanagedType.LPWStr)] string CreateObjectWithPropertiesOnly(IPortableDeviceValues values);
        void CreateObjectWithPropertiesAndData(IPortableDeviceValues values, out IStream data, ref int bestSize, nint cookie);
        [PreserveSig] int Delete(int options, IPortableDevicePropVariantCollection ids, out IPortableDevicePropVariantCollection? results);
    }

    [ComImport, Guid("10ece955-cf41-4728-bfa0-41eedf1bbf19"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumPortableDeviceObjectIDs
    {
        [PreserveSig] int Next(int count, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] nint[] ids, out int fetched);
    }

    [ComImport, Guid("7f6d695c-03df-4439-a809-59266beee3a6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPortableDeviceProperties
    {
        void GetSupportedProperties();
        void GetPropertyAttributes();
        IPortableDeviceValues GetValues([MarshalAs(UnmanagedType.LPWStr)] string id, IPortableDeviceKeyCollection? keys);
        IPortableDeviceValues SetValues([MarshalAs(UnmanagedType.LPWStr)] string id, IPortableDeviceValues values);
    }

    [ComImport, Guid("fd8878ac-d841-4d17-891c-e6829cdb6934"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPortableDeviceResources
    {
        void GetSupportedResources();
        void GetResourceAttributes();
        IStream GetStream([MarshalAs(UnmanagedType.LPWStr)] string id, in PropertyKey key, int mode, ref int bestSize);
    }

    [ComImport, Guid("88e04db3-1012-4d64-9996-f703a950d3f4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPortableDeviceDataStream
    {
        void Read(); void Write(); void Seek(); void SetSize(); void CopyTo(); void Commit(); void Revert(); void LockRegion(); void UnlockRegion(); void Stat(); void Clone();
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetObjectID();
        void Cancel();
    }

    [ComImport, Guid("6848f6f2-3155-4f86-b6f5-263eeeab3143"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPortableDeviceValues
    {
        void GetCount();
        void GetAt();
        void SetValue(in PropertyKey key, in PropVariant value);
        [PreserveSig] int GetValue(in PropertyKey key, out PropVariant value);
        void SetStringValue(in PropertyKey key, [MarshalAs(UnmanagedType.LPWStr)] string value);
        [PreserveSig] int GetStringValue(in PropertyKey key, out nint value);
        void SetUnsignedIntegerValue(in PropertyKey key, uint value);
        void GetUnsignedIntegerValue();
        void SetSignedIntegerValue();
        void GetSignedIntegerValue();
        void SetUnsignedLargeIntegerValue(in PropertyKey key, ulong value);
        [PreserveSig] int GetUnsignedLargeIntegerValue(in PropertyKey key, out ulong value);
        void SetSignedLargeIntegerValue();
        void GetSignedLargeIntegerValue();
        void SetFloatValue();
        void GetFloatValue();
        void SetErrorValue();
        [PreserveSig] int GetErrorValue(in PropertyKey key, out int value);
        void SetKeyValue();
        void GetKeyValue();
        void SetBoolValue();
        [PreserveSig] int GetBoolValue(in PropertyKey key, out bool value);
        void SetIUnknownValue();
        void GetIUnknownValue();
        void SetGuidValue(in PropertyKey key, in Guid value);
        [PreserveSig] int GetGuidValue(in PropertyKey key, out Guid value);
    }

    [ComImport, Guid("dada2357-e0ad-492e-98db-dd61c53ba353"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPortableDeviceKeyCollection
    {
        void GetCount();
        void GetAt();
        void Add(in PropertyKey key);
    }

    [ComImport, Guid("89b2e422-4f1b-4316-bcef-a44afea83eb3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPortableDevicePropVariantCollection
    {
        /// <summary>The header calls the number an input, but it is written to.</summary>
        void GetCount(ref int count);
        void GetAt(int index, ref PropVariant value);
        void Add(in PropVariant value);
    }
}
