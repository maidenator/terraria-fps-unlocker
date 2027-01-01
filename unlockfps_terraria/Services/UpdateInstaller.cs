using System.Diagnostics;
using System.Security.Cryptography;

namespace unlockfps_terraria.Services;

internal static class UpdateInstaller
{
    private static string Launcher => Environment.ProcessPath!;
    private static string Helper(string id) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TerrariaFpsUnlocker", "updates", id + ".exe");
    private static string Signal(string id) => @"Local\TerrariaFPSUpdate-" + id;
    private static string Stage(string target, string id) => target + "." + id + ".tmp";
#if PUBLISHED_LAUNCHER
    public static bool IsPublished => true;
#else
    public static bool IsPublished => false;
#endif

    public static async Task PrepareAsync(UpdateService service, UpdateInfo update, IProgress<long> progress, CancellationToken token, Action beforeInstall)
    {
        if (!IsPublished) throw new InvalidOperationException("Only published launchers can self-update.");
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Terraria.exe")))
                throw new InvalidOperationException("Move the launcher outside the Terraria folder before updating.");
        string id = Guid.NewGuid().ToString("N");
        string helper = Helper(id);
        string staged = Stage(Launcher, id);
        Directory.CreateDirectory(Path.GetDirectoryName(helper)!);
        string hash = await service.DownloadAsync(update, staged, progress, token);
        try
        {
            token.ThrowIfCancellationRequested();
            beforeInstall();
            File.Copy(Launcher, helper);
            using var ready = new EventWaitHandle(false, EventResetMode.AutoReset, Signal(id));
            using var process = Process.Start(new ProcessStartInfo(helper)
            {
                UseShellExecute = false,
                ArgumentList = { "--apply-update", id, Environment.ProcessId.ToString(), hash }
            }) ?? throw new IOException("Could not start the update helper.");
            if (!await Task.Run(() => ready.WaitOne(TimeSpan.FromSeconds(10))))
                throw new IOException("The update helper did not start.");
        }
        catch
        {
            Delete(staged);
            Delete(helper);
            throw;
        }
    }

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // Never accept a destination path from the command line. Only replace our still-running,
    // byte-identical launcher, with the verified file staged next to it on the same volume.
    public static void Apply(string[] args)
    {
        if (!IsPublished || args is not ["--apply-update", var id, var pid, var hash] || !Guid.TryParseExact(id, "N", out _) ||
            !int.TryParse(pid, out int parentId) || !Launcher.Equals(Helper(id), StringComparison.OrdinalIgnoreCase)) return;
        string? staged = null;
        try
        {
            using var parent = Process.GetProcessById(parentId);
            string target = parent.MainModule!.FileName;
            using var ready = EventWaitHandle.OpenExisting(Signal(id));
            using (var original = File.OpenRead(target))
            using (var copy = File.OpenRead(Launcher))
                if (!SHA256.HashData(original).SequenceEqual(SHA256.HashData(copy))) return;
            staged = Stage(target, id);
            ready.Set();
            if (!parent.WaitForExit(30000)) throw new IOException("Launcher did not exit. No update was installed.");
            if (ProcessService.IsVanillaTerrariaAlreadyRunning()) throw new IOException("Close Terraria before updating.");
            if (!Replace(target, staged, hash, () => StartAndConfirm(target, id, ready)))
            {
                bool restored = StartAndConfirm(target, id, ready);
                throw new IOException(restored ? "The update failed. The previous version was restored and restarted."
                    : "The update failed. The previous version was restored. Open the launcher manually.");
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Launcher update failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (staged != null) Delete(staged);
        }
    }

    internal static bool Replace(string target, string staged, string hash, Func<bool> restart)
    {
        string backup = staged + ".bak";
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                // ReplaceFile needs exclusive access. Re-open and verify the installed file before execution.
                using (var input = File.OpenRead(staged))
                    if (!Convert.ToHexString(SHA256.HashData(input)).Equals(hash, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Update checksum changed before installation.");
                File.Replace(staged, target, backup);
                break;
            }
            catch (IOException) when (attempt < 4 && File.Exists(staged) && !File.Exists(backup)) { Thread.Sleep(250); }
        }
        bool verified;
        try
        {
            using var installed = File.OpenRead(target);
            verified = Convert.ToHexString(SHA256.HashData(installed)).Equals(hash, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            if (File.Exists(backup))
            {
                try { File.Replace(backup, target, null); } catch { }
            }
            throw;
        }

        if (!verified)
        {
            File.Replace(backup, target, null);
            return false;
        }

        if (restart())
        {
            Delete(backup);
            return true;
        }

        File.Replace(backup, target, null);
        return false;
    }

    private static bool StartAndConfirm(string target, string id, EventWaitHandle ready)
    {
        Process? process;
        try
        {
            process = Process.Start(new ProcessStartInfo(target)
            {
                UseShellExecute = false, ArgumentList = { "--updated", id }
            });
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
        if (process == null) return false;
        using (process)
        {
            for (int i = 0; i < 300; i++)
            {
                if (ready.WaitOne(100)) return true;
                if (process.HasExited) return ready.WaitOne(0);
            }
            // A slow or blocked startup may still be running. Never kill it or discard its backup.
            throw new IOException("Startup was not confirmed. The previous executable was retained as a .bak file.");
        }
    }

    public static bool ConfirmStartup(string[] args)
    {
        if (args is not ["--updated", var id] || !Guid.TryParseExact(id, "N", out _) ||
            !EventWaitHandle.TryOpenExisting(Signal(id), out var ready)) return false;
        using (ready) ready.Set();
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < 20 && File.Exists(Helper(id)); i++)
            {
                await Task.Delay(500);
                Delete(Helper(id));
            }
        });
        return true;
    }
}
