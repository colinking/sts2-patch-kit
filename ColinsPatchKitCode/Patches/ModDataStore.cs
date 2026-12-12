using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Saves;

namespace ColinsPatchKit.ColinsPatchKitCode.Patches;

// The mod's own data files (per Steam account, local only, outside Steam Cloud).
//
// v0.115.0 added MegaCrit.Sts2.Core.Modding.ModStorage for this; stable v0.111.1 lacks it, so it is
// never compile-time referenced (see CLAUDE.md "Dual game-branch support"). The writer is picked by
// feature detection, not by game version: whenever the loaded sts2.dll has ModStorage, every read and
// write goes through it, so stable switches over on its own once it reaches v0.115.0. Without it, a
// fallback writes the very same folder ModStorage uses — the account-scoped base path joined with
// "mod_data", ModStorageRules.FolderNameFor(modId), and "data" — with the same temp-file-then-rename
// write (and ModStorage's ".<name>.tmp" temp name, which it sweeps at startup), so
// ModStorage finds the fallback's files unchanged after the switch. Delete the fallback once both
// live branches have ModStorage.
//
// Names are relative to the data folder with '/' between subfolders, and must satisfy ModStorage's
// rules (at most 72 characters, no leading dots, no reserved characters); callers only pass fixed,
// known-good names. Failures are logged as warnings, as ModStorage itself does, so a bad write never
// pops BaseLib's error log window mid-run.
public static class ModDataStore
{
    // Debug flag for the e2e harness: forces the fallback writer even where ModStorage exists, to
    // check both writers share a folder.
    private const string ForceFallbackFlag = "moddata-fallback";

    private static readonly Lazy<Backend> Store = new(CreateBackend);

    // Which writer is in use, for logs and the e2e harness: "ModStorage" or "fallback".
    public static string Kind => Store.Value.Kind;

    // The data folder's absolute path, for logs and the e2e harness.
    public static string FolderPath => Store.Value.FolderPath;

    public static bool WriteText(string name, string text)
    {
        try
        {
            return Store.Value.Write(name, text);
        }
        catch (Exception e)
        {
            MainFile.Logger.Warn($"ModDataStore: failed to write '{name}': {e.GetBaseException().Message}");
            return false;
        }
    }

    public static string? ReadText(string name)
    {
        try
        {
            return Store.Value.Read(name);
        }
        catch (Exception e)
        {
            MainFile.Logger.Warn($"ModDataStore: failed to read '{name}': {e.GetBaseException().Message}");
            return null;
        }
    }

    // Deletes a file; true when it's gone (or was never there).
    public static bool Delete(string name)
    {
        try
        {
            return Store.Value.Delete(name);
        }
        catch (Exception e)
        {
            MainFile.Logger.Warn($"ModDataStore: failed to delete '{name}': {e.GetBaseException().Message}");
            return false;
        }
    }

    // The folder the fallback writes, for the e2e harness to check it's ModStorage's.
    internal static string FallbackFolderPath()
    {
        // ModStorage's data calls use the "data" subfolder of the mod's folder ("scratch" is the other).
        return Path.Join(
            ProjectSettings.GlobalizePath(
                UserDataPathProvider.GetAccountScopedBasePath("mod_data").PathJoin(FolderNameFor(MainFile.ModId))),
            "data");
    }

    // Writes through the fallback whatever the live writer is, for the e2e harness to check
    // ModStorage reads the fallback's files.
    internal static bool WriteWithFallback(string name, string text)
    {
        return FallbackWrite(FallbackFolderPath(), name, text);
    }

    // ModStorageRules.FolderNameFor, reproduced for the fallback: the lowercased id with anything
    // outside [-_0-9a-z] replaced by '_', cut to 32 characters, then '-' and the first 8 bytes of the
    // SHA-256 of the id (as given, not lowercased) in lowercase hex.
    public static string FolderNameFor(string modId)
    {
        StringBuilder name = new();
        foreach (char c in modId.ToLowerInvariant())
        {
            if (name.Length == 32)
            {
                break;
            }
            bool allowed = c is '-' or '_' or (>= '0' and <= '9') or (>= 'a' and <= 'z');
            name.Append(allowed ? c : '_');
        }
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(modId));
        return $"{name}-{Convert.ToHexStringLower(hash, 0, 8)}";
    }

    private static Backend CreateBackend()
    {
        bool forceFallback = CommandLineHelper.TryGetValue(ForceFallbackFlag, out _);
        Type? storageType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Modding.ModStorage");
        if (storageType != null && !forceFallback && TryModStorage(storageType) is { } modStorage)
        {
            return modStorage;
        }
        string folder = FallbackFolderPath();
        Backend fallback = new("fallback", folder,
            (name, text) => FallbackWrite(folder, name, text),
            name => FallbackRead(folder, name),
            name => FallbackDelete(folder, name));
        MainFile.Logger.Info($"ModDataStore: using the fallback writer ({folder}){(forceFallback ? " (forced by --" + ForceFallbackFlag + ")" : "")}");
        return fallback;
    }

    // The ModStorage writer, or null (logged) if its surface doesn't match what this expects, in
    // which case the fallback writes the same folder instead.
    private static Backend? TryModStorage(Type storageType)
    {
        try
        {
            object storage = AccessTools.Method(storageType, "For", new[] { typeof(string) })!
                .Invoke(null, new object[] { MainFile.ModId })!;
            MethodInfo write = AccessTools.Method(storageType, "WriteText", new[] { typeof(string), typeof(string) })!;
            MethodInfo read = AccessTools.Method(storageType, "ReadText", new[] { typeof(string) })!;
            MethodInfo delete = AccessTools.Method(storageType, "Delete", new[] { typeof(string) })!;
            // Private; only read to report the folder, so a rename just blanks the log path.
            string dataDir = AccessTools.Field(storageType, "_dataDir")?.GetValue(storage) as string ?? "";
            Backend backend = new(
                "ModStorage",
                dataDir,
                (name, text) => (bool)write.Invoke(storage, new object[] { name, text })!,
                name => (string?)read.Invoke(storage, new object[] { name }),
                name => (bool)delete.Invoke(storage, new object[] { name })!);
            MainFile.Logger.Info($"ModDataStore: using ModStorage ({backend.FolderPath})");
            return backend;
        }
        catch (Exception e)
        {
            MainFile.Logger.Warn($"ModDataStore: couldn't use ModStorage, using the fallback writer: {e.GetBaseException().Message}");
            return null;
        }
    }

    private static bool FallbackWrite(string folder, string name, string text)
    {
        string path = Path.Combine(folder, name.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Same shape as ModStorage.ReplaceFile: a dot-prefixed temp file beside the target, flushed to
        // disk, then moved over the target in one step.
        string temp = Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + ".tmp");
        try
        {
            using (FileStream stream = new(temp, FileMode.Create, System.IO.FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.UTF8.GetBytes(text));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception e)
        {
            MainFile.Logger.Warn($"ModDataStore: fallback write of '{name}' failed: {e.Message}");
            try
            {
                File.Delete(temp);
            }
            catch (Exception)
            {
                // Best effort; a stale temp file is harmless.
            }
            return false;
        }
    }

    private static string? FallbackRead(string folder, string name)
    {
        string path = Path.Combine(folder, name.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
    }

    private static bool FallbackDelete(string folder, string name)
    {
        string path = Path.Combine(folder, name.Replace('/', Path.DirectorySeparatorChar));
        File.Delete(path);
        return true;
    }

    private sealed record Backend(
        string Kind,
        string FolderPath,
        Func<string, string, bool> Write,
        Func<string, string?> Read,
        Func<string, bool> Delete);
}
