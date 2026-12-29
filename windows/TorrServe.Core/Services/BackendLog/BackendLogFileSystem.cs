using System.Collections.Generic;
using System.IO;

namespace TorrServe.Core.Services.BackendLog;

/// <summary>
/// File-system seam for the rolling log writer. Tests use it to simulate
/// access denied, disk full and failed rotation without touching real paths.
/// </summary>
public interface IBackendLogFileSystem
{
    bool DirectoryExists(string path);
    void CreateDirectory(string path);
    bool FileExists(string path);
    long GetFileLength(string path);
    IEnumerable<string> EnumerateFiles(string directory);
    Stream OpenAppend(string path);
    void MoveFile(string sourcePath, string destinationPath, bool overwrite);
    void DeleteFile(string path);
}

public sealed class PhysicalBackendLogFileSystem : IBackendLogFileSystem
{
    public bool DirectoryExists(string path) => Directory.Exists(path);

    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public bool FileExists(string path) => File.Exists(path);

    public long GetFileLength(string path)
    {
        if (!File.Exists(path)) return 0;
        return new FileInfo(path).Length;
    }

    public IEnumerable<string> EnumerateFiles(string directory) => Directory.EnumerateFiles(directory);

    public Stream OpenAppend(string path)
        => new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.None);

    public void MoveFile(string sourcePath, string destinationPath, bool overwrite)
        => File.Move(sourcePath, destinationPath, overwrite);

    public void DeleteFile(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }
}
