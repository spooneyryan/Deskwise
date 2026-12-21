using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace Deskwise;

/// <summary>
/// Deskwise has no installer, so this is its uninstaller: it takes back everything Deskwise set up in Windows
/// (Start with Windows, the link handler) and, if asked, its settings. The exe can't delete itself while it runs,
/// so the last step shows it in Explorer for the user to delete.
/// </summary>
static class Removal
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string OwnKey = @"Software\Deskwise";

    /// <summary>The files Deskwise writes next to its config. Only these are deleted, never the whole folder's contents.</summary>
    static readonly string[] SettingsFiles = ["config.json", "config.json.bak", "deskwise.log"];

    /// <summary>
    /// Asks whether to remove Deskwise and whether to delete its settings, then removes it. Returns false if the
    /// user cancelled, so nothing changed.
    /// </summary>
    public static bool AskAndRemove(string configPath, Action beforeDeletingSettings)
    {
        string folder = Path.GetDirectoryName(configPath)!;
        bool linksDefault = Links.LinkOpener.IsDefault;
        var go = MessageBox.Show(
            "Remove Deskwise from this PC?\n\n" +
            "• It stops starting with Windows.\n" +
            "• It's taken out of the apps that can open links." +
            (linksDefault ? " Links will ask which browser to use the next time you click one.\n" : "\n") +
            "• Deskwise quits.\n\n" +
            "Then delete Deskwise.exe to finish. Windows settings you changed through Deskwise, such as which display a " +
            "touchscreen goes to, stay as they are.",
            "Remove Deskwise", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (go != MessageBoxResult.OK) return false;

        var settings = MessageBox.Show(
            $"Delete your rules and settings too?\n\n{folder}\n\nChoose No to keep them, in case you use Deskwise again.",
            "Remove Deskwise", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        bool deleteSettings = settings == MessageBoxResult.Yes;
        if (deleteSettings) beforeDeletingSettings();

        var problems = Remove(configPath, deleteSettings);
        if (problems.Count > 0)
            MessageBox.Show("Deskwise is removed, except:\n\n" + string.Join("\n", problems), "Remove Deskwise",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        ShowExe();
        return true;
    }

    /// <summary>Removes Deskwise without asking. Returns what couldn't be removed, if anything.</summary>
    public static List<string> Remove(string configPath, bool deleteSettings)
    {
        var problems = new List<string>();
        void Try(string what, Action step)
        {
            try { step(); }
            catch (Exception ex) { problems.Add($"{what}: {ex.Message}"); }
        }

        Try("Start with Windows", () =>
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            run?.DeleteValue("Deskwise", throwOnMissingValue: false);
        });
        Try("Opening links", Links.LinkOpener.Unregister);
        Try("Remembered browser", () => Registry.CurrentUser.DeleteSubKeyTree(OwnKey, throwOnMissingSubKey: false));
        if (deleteSettings)
        {
            string folder = Path.GetDirectoryName(configPath)!;
            foreach (var name in SettingsFiles)
                Try(name, () => File.Delete(Path.Combine(folder, name)));
            // A config passed with --config might sit in a folder with other files; only an emptied folder goes.
            Try("Settings folder", () => { if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); });
        }
        return problems;
    }

    /// <summary>Opens Explorer with Deskwise.exe selected, so the user can delete it.</summary>
    static void ShowExe()
    {
        try
        {
            if (Environment.ProcessPath is { } exe)
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{exe}\"") { UseShellExecute = true });
        }
        catch (Exception) { /* nothing more to do */ }
    }
}
