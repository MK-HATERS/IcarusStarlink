using System.IO;
using IcarusStarlink.Core.Ue4ss;

namespace IcarusStarlink.App.ViewModels;

public sealed partial class ServerViewModel
{
    /// <summary>
    /// A server whose UE4SS is set up the old way: UE4SS.dll, Mods\ and UE4SS-settings.ini directly
    /// in Binaries\Win64 (the official 3.0.1 zip unpacked by hand). UE4SS 4 looks only in the ue4ss
    /// folder, so a loader sync moves the player's part of it there, as the game's own install does
    /// locally (Ue4ssOldLayout).
    /// </summary>
    /// <param name="PlayerMods">The player's mods in the old Mods folder (UE4SS's own built-ins left out).</param>
    /// <param name="HasModsTxt">The old Mods folder has a mods.txt (which mods are on).</param>
    /// <param name="Files">The player's settings files directly in Win64 (UE4SS-settings.ini and the like).</param>
    /// <param name="Folders">The player's folders directly in Win64 (UE4SS_Signatures).</param>
    private sealed record RemoteOldLayout(IReadOnlyList<string> PlayerMods, bool HasModsTxt, IReadOnlyList<string> Files, IReadOnlyList<string> Folders)
    {
        public bool HasSettings => Files.Contains(Ue4ssServerFiles.SettingsFileName, StringComparer.OrdinalIgnoreCase);

        /// <summary>"your 2 mods (A, B), which ones are on, and your UE4SS settings" for the confirmation.</summary>
        public string Describe()
        {
            var parts = new List<string>();
            if (PlayerMods.Count > 0)
            {
                parts.Add(PlayerMods.Count == 1 ? $"the mod {PlayerMods[0]}" : $"its {PlayerMods.Count} mods ({string.Join(", ", PlayerMods)})");
            }

            if (HasModsTxt)
            {
                parts.Add("which mods are on");
            }

            if (HasSettings)
            {
                parts.Add("its UE4SS settings");
            }

            return parts.Count == 0 ? "its UE4SS files"
                : parts.Count == 1 ? parts[0]
                : $"{string.Join(", ", parts.Take(parts.Count - 1))} and {parts[^1]}";
        }
    }

    /// <summary>What the server's Win64 folder shows of an old setup; null when it has none or couldn't be listed.</summary>
    private async Task<RemoteOldLayout?> FindRemoteOldLayoutAsync()
    {
        var win64 = await TryListRemoteAsync(RemoteWin64Path);
        if (!win64.Any(e => !e.IsDirectory && string.Equals(e.Name, "UE4SS.dll", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var mods = win64.Any(e => e.IsDirectory && string.Equals(e.Name, "Mods", StringComparison.OrdinalIgnoreCase))
            ? await TryListRemoteAsync($"{RemoteWin64Path}/Mods")
            : [];
        return new RemoteOldLayout(
            [.. mods.Where(e => e.IsDirectory && !Ue4ssFrameworkMods.Known.Contains(e.Name)).Select(e => e.Name).Order(StringComparer.OrdinalIgnoreCase)],
            mods.Any(e => !e.IsDirectory && string.Equals(e.Name, "mods.txt", StringComparison.OrdinalIgnoreCase)),
            [.. Ue4ssOldLayout.PlayerFiles.Where(f => win64.Any(e => !e.IsDirectory && string.Equals(e.Name, f, StringComparison.OrdinalIgnoreCase)))],
            [.. Ue4ssOldLayout.PlayerFolders.Where(f => win64.Any(e => e.IsDirectory && string.Equals(e.Name, f, StringComparison.OrdinalIgnoreCase)))]);
    }

    /// <summary>
    /// Runs after the new loader files are on the server, before dwmapi.dll. UE4SS's own mods
    /// (shared, Keybinds) go up from the game, which also makes the ue4ss\Mods folder. Then the
    /// player's mods, mods.txt and settings are renamed into the ue4ss folder on the server, never
    /// over something already there, and the old UE4SS.dll is renamed so it is kept but no longer
    /// loaded. Each step is passed to <paramref name="changed"/> as it happens. Returns what stayed
    /// in Win64 because the ue4ss folder already had one of that name, and the old dll's new name.
    /// </summary>
    private async Task<(IReadOnlyList<string> Left, string KeptDll)> MoveRemoteOldLayoutAsync(RemoteOldLayout old, string gameModsFolder, Action<string> changed)
    {
        foreach (var framework in new[] { "shared", "Keybinds" })
        {
            var source = Path.Combine(gameModsFolder, framework);
            if (!Directory.Exists(source))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = $"Mods/{framework}/{Path.GetRelativePath(source, file).Replace('\\', '/')}";
                await ReplaceRemoteFileAsync(file, $"{RemoteLoaderPath}/{relative}", () => changed(relative));
                changed(relative);
            }
        }

        var left = new List<string>();
        var newMods = await TryListRemoteAsync(RemoteModsRootPath);
        bool InNewMods(string name, bool folder) => newMods.Any(e => e.IsDirectory == folder && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));

        foreach (var mod in old.PlayerMods)
        {
            if (InNewMods(mod, folder: true))
            {
                left.Add($"Mods/{mod}");
                continue;
            }

            await _connectedClient!.RenameDirectoryAsync($"{RemoteWin64Path}/Mods/{mod}", $"{RemoteModsRootPath}/{mod}");
            changed($"moved Mods/{mod}");
        }

        if (old.HasModsTxt)
        {
            if (InNewMods("mods.txt", folder: false))
            {
                left.Add("Mods/mods.txt");
            }
            else
            {
                await _connectedClient!.RenameFileAsync($"{RemoteWin64Path}/Mods/mods.txt", $"{RemoteModsRootPath}/mods.txt");
                changed("moved Mods/mods.txt");
            }
        }

        var newRoot = await TryListRemoteAsync(RemoteLoaderPath);
        bool InNewRoot(string name, bool folder) => newRoot.Any(e => e.IsDirectory == folder && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
        foreach (var file in old.Files)
        {
            if (InNewRoot(file, folder: false))
            {
                left.Add(file);
                continue;
            }

            await _connectedClient!.RenameFileAsync($"{RemoteWin64Path}/{file}", $"{RemoteLoaderPath}/{file}");
            changed($"moved {file}");
        }

        foreach (var folder in old.Folders)
        {
            if (InNewRoot(folder, folder: true))
            {
                left.Add(folder);
                continue;
            }

            await _connectedClient!.RenameDirectoryAsync($"{RemoteWin64Path}/{folder}", $"{RemoteLoaderPath}/{folder}");
            changed($"moved {folder}");
        }

        var kept = $"UE4SS.dll.old-{DateTime.Now:yyyyMMdd-HHmmss}";
        await _connectedClient!.RenameFileAsync($"{RemoteWin64Path}/UE4SS.dll", $"{RemoteWin64Path}/{kept}");
        changed($"renamed UE4SS.dll to {kept}");
        return (left, kept);
    }
}
