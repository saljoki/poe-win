using System.Text.Json;
using Poe.Providers;

namespace PoeWin;

internal sealed partial class DesktopSession
{
    // Selecting an installed executable grants no permission. The owner decision never comes over this pipe.
    // A correction must match an unapproved record from startup. Holds are separate.
    void SaveSelection(string? provider, string? executable)
    {
        if (!OperatingSystem.IsWindows() || providersDirectory is null || executable is null)
            throw new InvalidDataException();
        var family = provider switch
        {
            "Claude" => NativeFamily.Claude,
            "Codex" => NativeFamily.Codex,
            _ => throw new InvalidDataException()
        };
        int index = Array.FindIndex(notices, n => n.Provider == provider && n.CanEnroll);
        if (index < 0 || !DesktopProviderEnrollment.LocalExecutable(executable, family) ||
            Path.GetFullPath(executable) != executable || new DriveInfo(executable[..3]).DriveType != DriveType.Fixed)
            throw new InvalidDataException();

        string path = executable[..3];
        foreach (string part in executable[3..].Split('\\'))
        {
            path = Path.Combine(path, part);
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidDataException();
        }
        if (!File.Exists(path)) throw new InvalidDataException();

        var config = new DesktopProviderEnrollment.Configuration(executable, DesktopProviderEnrollment.ClientDefaultModel, null);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(config, Json);
        _ = DesktopProviderEnrollment.Parse(bytes, family);
        RoomsPilot.CheckPrivate(new DirectoryInfo(providersDirectory));
        string target = Path.Combine(providersDirectory, family == NativeFamily.Claude ? "claude.json" : "codex.json");
        string temp = Path.Combine(providersDirectory, Guid.NewGuid().ToString("N") + ".tmp");
        using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            try
            {
                file.Write(bytes);
                file.Flush(true);
            }
            catch
            {
                file.Dispose();
                File.Delete(temp);
                throw;
            }
        }
        try
        {
            RoomsPilot.CheckPrivate(new FileInfo(temp));
            StoreSelection(temp, target, notices[index]);
        }
        finally { File.Delete(temp); }
        notices[index] = new(family.ToString(), "Saved on this PC. Reopen Poe to check availability. Sign-in has not been checked.");
    }

    internal static void StoreSelection(string temp, string target, DesktopProviderNotice notice)
    {
        if (!notice.CanEnroll) throw new InvalidDataException();
        if (notice.CanCorrect is not { } matches)
        {
            File.Move(temp, target, overwrite: false);
            return;
        }

        // Move the old record aside and check the bytes again in case the owner
        // changed it between inspection and rename. Never overwrite a new grant.
        if (!matches(target)) throw new InvalidDataException();
        string prior = temp + ".prior";
        File.Move(target, prior, overwrite: false);
        try
        {
            if (!matches(prior)) throw new InvalidDataException();
            File.Move(temp, target, overwrite: false);
        }
        catch
        {
            File.Move(prior, target, overwrite: false);
            throw;
        }
        File.Delete(prior);
    }
}
