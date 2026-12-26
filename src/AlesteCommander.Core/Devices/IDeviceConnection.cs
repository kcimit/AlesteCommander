namespace AlesteCommander.Core.Devices;

/// <summary>A file or a directory on a phone or camera. A storage, such as its memory card, counts as a directory.</summary>
/// <param name="Id">Only known to the connection it comes from.</param>
/// <param name="Modified">In UTC, or null when the device does not tell.</param>
public sealed record DeviceEntry(string Id, string Name, bool IsDirectory, long Size = 0, DateTime? Modified = null, bool IsHidden = false, bool IsProtected = false);

/// <summary>
/// An open phone or camera. For one thread; only the token may come from others. Every member can take long, and throws an IOException when the device does not answer or refuses.
/// </summary>
public interface IDeviceConnection : IDisposable
{
    /// <summary>The name that the device gives itself, such as "Pixel 11". Windows shows another one until the Explorer has opened it once.</summary>
    string? Name { get; }

    /// <summary>Null when the device does not tell.</summary>
    string? Serial { get; }

    /// <summary>What a directory contains, one by one as the device tells it. With null these are the storages.</summary>
    IEnumerable<DeviceEntry> List(string? directory);

    /// <summary>What is known about one entry now, or null when it is gone.</summary>
    DeviceEntry? Get(string id);

    Stream Read(string file);

    /// <summary>Makes a new file. When reading throws, nothing is left of it as far as the device allows that.</summary>
    /// <param name="modifiedUtc">Null when that is not known.</param>
    /// <param name="read">Fills the buffer and gives the number of bytes, 0 at the end.</param>
    /// <returns>The id of the new file.</returns>
    string Write(string directory, string name, long size, DateTime? modifiedUtc, Func<byte[], int> read);

    string MakeDirectory(string directory, string name);

    void Rename(string id, string name);

    /// <summary>Deletes for good. A directory has to be empty.</summary>
    void Delete(string id);

    /// <summary>Free bytes on a storage, or null when the device does not tell.</summary>
    long? FreeSpace(string storage);
}
