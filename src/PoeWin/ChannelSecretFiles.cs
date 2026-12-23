using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Poe.Collaboration.Channels;

namespace PoeWin;

// C27 credential store for the Rooms chat transports (#126): one protected file per name, in a folder that only an
// administrator can write and the Rooms host can only read. The file carries its own name inside the protected
// payload, so a renamed or copied file, or another lane's credential, is never returned.
internal sealed class ChannelSecretFiles(string directory, Action<FileSystemInfo> checkAccess,
    Func<byte[], byte[]> protect, Func<byte[], byte[]> unprotect) : IChannelSecretStore
{
    const int MaxFileBytes = 16 * 1024;
    static readonly Regex Name = new(@"\Apoe-rooms-(?:telegram|whatsapp)-[A-Za-z0-9_.-]{1,128}\z", RegexOptions.CultureInvariant);

    // Machine DPAPI, as for the alert and chat credentials: the folder's access list is what limits who can read it.
    internal static ChannelSecretFiles ForWindows(string directory, Action<FileSystemInfo> checkAccess) =>
        new(directory, checkAccess, Notifier.Protect, Notifier.Unprotect);

    string PathOf(ChannelSecretName name) => Name.IsMatch(name.Name)
        ? Path.Combine(directory, name.Name + ".dpapi") : throw new ArgumentException("Invalid channel credential name.");

    void CheckFolder() => checkAccess(new DirectoryInfo(directory));

    // Null for anything but exactly this credential, readable and protected. The transports read it for every request,
    // so a deletion takes effect on the next one.
    public ChannelSecret? Read(ChannelSecretName name)
    {
        byte[]? clear = null;
        try
        {
            string path = PathOf(name);
            if (!File.Exists(path)) return null;
            CheckFolder();
            checkAccess(new FileInfo(path));
            SyntheticReport.RequireSingleLink(path);
            byte[] cipher;
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (file.Length is 0 or > MaxFileBytes) return null;
                cipher = new byte[file.Length];
                file.ReadExactly(cipher);
            }
            clear = unprotect(cipher);
            byte[] header = Header(name);
            if (clear.Length <= header.Length || !clear.AsSpan(0, header.Length).SequenceEqual(header)) return null;
            var value = new char[Encoding.UTF8.GetMaxCharCount(clear.Length - header.Length)];
            try { return new ChannelSecret(value.AsSpan(0, Encoding.UTF8.GetChars(clear.AsSpan(header.Length), value))); }
            finally { Array.Clear(value); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException) { return null; }
        finally { if (clear != null) CryptographicOperations.ZeroMemory(clear); }
    }

    public void Write(ChannelSecretName name, ChannelSecret secret)
    {
        string path = PathOf(name);
        CheckFolder();
        byte[] value = secret.ExportUtf8(), header = Header(name), clear = new byte[header.Length + value.Length];
        try
        {
            header.CopyTo(clear, 0);
            value.CopyTo(clear, header.Length);
            ChannelFiles.Replace(path, protect(clear));
        }
        finally { CryptographicOperations.ZeroMemory(value); CryptographicOperations.ZeroMemory(clear); }
    }

    // Unlike Read, a failure to delete is reported: the operator must know the credential is still there.
    public bool Delete(ChannelSecretName name)
    {
        string path = PathOf(name);
        try { _ = File.GetAttributes(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
        CheckFolder();
        File.Delete(path);
        return true;
    }

    static byte[] Header(ChannelSecretName name) => Encoding.UTF8.GetBytes(name.Name + "\n");
}
