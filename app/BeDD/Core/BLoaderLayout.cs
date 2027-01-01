using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace BeDD.Core;

internal static class BLoaderLayout
{
    internal static void WritePolicy(string root)
    {
        var config = new JsonObject
        {
            ["enable_redirection"] = true,
            ["redirection_root"] = "Minecraft Bedrock",
            ["enable_debug_console"] = false,
            ["disable_mod_loading"] = false,
            ["enable_network_hooks"] = false,
            ["enable_cosmetics"] = false,
            ["enable_community_capes"] = false,
            ["enable_mc_bug_fix"] = false,
            ["enable_custom_cloud_saves"] = false,
            ["log_level"] = "info"
        };
        var manifest = new JsonObject
        {
            ["name"] = "PreLoader",
            ["type"] = "preloader-bootstrap",
            ["entry"] = "PreLoader.dll"
        };
        // Never let an absolute base-instance path redirect discovery outside the clone.
        var preloader = new JsonObject
        {
            ["version"] = 1,
            ["colorLog"] = true,
            ["logLevel"] = 4,
            ["logPath"] = "./logs/",
            ["modsPath"] = "./mods/"
        };
        FileLinks.ReplaceFile(Path.Combine(root, "PreLoaderConfig.json"), JsonText.Indented(preloader));
        FileLinks.ReplaceFile(Path.Combine(root, "config.json"), JsonText.Indented(config));
        FileLinks.ReplaceFile(Path.Combine(root, "mods/PreLoader/bloader.json"), JsonText.Indented(manifest));
    }

    internal static string Digest(string path)
    {
        CglClones.Plain(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    internal static void Prepare(string dir, CloneRecord record)
    {
        foreach (var name in new[] { ".bedd", "mods/PreLoader", "mods/BeDD/BeDD.dll", "Minecraft Bedrock" })
            CglClones.Plain(Path.Combine(dir, name));
        if (!File.Exists(Path.Combine(dir, CglClones.Preloader)) ||
            CglClones.RuntimeDigest(dir) != record.RuntimeDigest)
            throw CglClient.Error("refresh_required");
        foreach (var stale in new[] { ".copper-instance-source-id", "CopperCoreHook.dll", "LeviLauncher.dll", "PreLoader.dll" })
            if (Path.Exists(Path.Combine(dir, stale))) throw CglClient.Error("refresh_required");

        var kit = Path.Combine(AppContext.BaseDirectory, "loader");
        var loader = Path.Combine(kit, "BLoader.dll");
        var prepare = Path.Combine(kit, "BeDDPrepare.exe");
        if (!File.Exists(loader) || !File.Exists(prepare)) throw CglClient.Error("bloader_missing");
        WritePolicy(dir);
        var local = Path.Combine(dir, "BLoader.dll");
        if (!File.Exists(local) || Digest(local) != Digest(loader))
        {
            var tmp = Path.Combine(dir, ".bedd", Guid.NewGuid().ToString("N"));
            File.Copy(loader, tmp);
            File.Move(tmp, local, true);
        }
        // Only the disposable clone image changes. Bind the cache to both
        // the source executable and the exact preparation tool.
        var exe = Path.Combine(dir, Launcher.GameExe);
        var stamp = Path.Combine(dir, ".bedd", "bloader-image");
        var pending = Path.Combine(dir, ".bedd", "game.pending");
        var source = Path.Combine(record.BaseDir, Launcher.GameExe);
        var original = Digest(source);
        var key = original + "-" + Digest(prepare);
        var digest = Digest(exe);
        if (File.Exists(stamp) && File.ReadAllText(stamp) == key + "-" + digest) return;

        if (digest != original)
        {
            var restored = Path.Combine(dir, ".bedd", Guid.NewGuid().ToString("N"));
            File.Copy(source, restored);
            if (Digest(restored) != original) throw CglClient.Error("source_changed");
            File.Move(restored, exe, true);
        }
        if (File.Exists(pending)) { CglClones.Plain(pending); File.Delete(pending); }
        using var process = Process.Start(new ProcessStartInfo(prepare)
        {
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw CglClient.Error("image_prepare");
        if (!process.WaitForExit(60000)) { process.Kill(); throw CglClient.Error("image_timeout"); }
        if (process.ExitCode != 0 || !File.Exists(pending)) throw CglClient.Error("image_prepare");
        var value = key + "-" + Digest(pending);
        File.Move(pending, exe, true);
        FileLinks.ReplaceFile(stamp, System.Text.Encoding.UTF8.GetBytes(value));
    }
}
