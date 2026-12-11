namespace CustodyLog.Canary.CoreBoundary;

// One type per file-system access the core rule bans (tests/CustodyLog.Architecture.Tests).

/// <summary>Uses System.IO.File.</summary>
public static class UsesFile
{
    public static string Read(string path) => File.ReadAllText(path);
}

/// <summary>Uses System.IO.FileInfo.</summary>
public static class UsesFileInfo
{
    public static long Size(string path) => new FileInfo(path).Length;
}

/// <summary>Uses System.IO.Directory.</summary>
public static class UsesDirectory
{
    public static string[] List(string path) => Directory.GetFiles(path);
}

/// <summary>Uses System.IO.DirectoryInfo.</summary>
public static class UsesDirectoryInfo
{
    public static bool Exists(string path) => new DirectoryInfo(path).Exists;
}

/// <summary>Uses System.IO.FileStream.</summary>
public static class UsesFileStreamType
{
    public static Stream Open(string path) => new FileStream(path, FileMode.Open);
}

/// <summary>Uses System.IO.Path.</summary>
public static class UsesPath
{
    public static string Full(string path) => Path.GetFullPath(path);
}

/// <summary>Opens a file through the StreamReader path constructor.</summary>
public static class UsesStreamReaderOnPath
{
    public static TextReader Open(string path) => new StreamReader(path);
}

/// <summary>Opens a file through the StreamWriter path constructor.</summary>
public static class UsesStreamWriterOnPath
{
    public static TextWriter Open(string path) => new StreamWriter(path);
}

/// <summary>In-memory streams and readers over a stream; the file-system rule must not report it.</summary>
public static class UsesInMemoryStreams
{
    public static string Read(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
