using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace DeskBox.Services;

/// <summary>
/// "Your widgets": every custom widget you import or build is kept as a package in
/// %USERPROFILE%\DeskOS\widgets, so it stays available in the Add widget drawer after a restart
/// and after you remove it from the desktop. Built-in widgets aren't copied; they ship with DeskOS.
/// </summary>
internal static class DeskOSWidgetLibrary
{
    public const string Extension = ".dbxwidget";

    /// <summary>A saved widget: its manifest id, name, description and the package on disk.</summary>
    public sealed record Entry(string Id, string Name, string Description, string Icon, string PackagePath);

    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "DeskOS", "widgets");

    /// <summary>True for widgets worth keeping: not built in (deskbox.*), not official, with an id.</summary>
    public static bool ShouldKeep(string? manifestId, string? origin) =>
        !string.IsNullOrWhiteSpace(manifestId) &&
        !manifestId.StartsWith("deskbox.", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(origin, "official", StringComparison.OrdinalIgnoreCase);

    /// <summary>"custom.open-loops" → "custom.open-loops.dbxwidget"; anything unsafe in a file name becomes '-'.</summary>
    public static string FileNameFor(string manifestId)
    {
        var name = new StringBuilder(manifestId.Length);
        foreach (char c in manifestId.Trim())
        {
            name.Append(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '-');
        }

        string stem = name.ToString().Trim('.', '-');
        return (stem.Length == 0 ? "widget" : stem) + Extension;
    }

    public static string PathFor(string manifestId) => Path.Combine(Folder, FileNameFor(manifestId));

    /// <summary>Keeps a copy of an imported package (a later import of the same widget replaces it).</summary>
    public static void RememberPackage(string packagePath, string manifestId, string? origin)
    {
        if (!ShouldKeep(manifestId, origin) || !File.Exists(packagePath))
        {
            return;
        }

        try
        {
            string target = PathFor(manifestId);
            if (string.Equals(Path.GetFullPath(packagePath), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Directory.CreateDirectory(Folder);
            // A copy into DeskOS's own library folder; the user's package is only read.
            using (FileStream source = new(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (FileStream copy = new(target, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                source.CopyTo(copy);
            }

            App.Log($"[DeskOS.Library] Saved {manifestId}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            App.Log($"[DeskOS.Library] Could not save {manifestId}: {ex.Message}");
        }
    }

    /// <summary>Saves a widget that's on the desktop (built in Studio, or imported before the library existed).</summary>
    public static async Task RememberInstanceAsync(string widgetId, string manifestId, string? origin, bool replace)
    {
        if (!ShouldKeep(manifestId, origin))
        {
            return;
        }

        string target = PathFor(manifestId);
        if (!replace && File.Exists(target))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Folder);
            await CustomWidgetPackageService.ExportSharePackageAsync(widgetId, target, sanitizeForSharing: false);
            App.Log($"[DeskOS.Library] Saved {manifestId} from widget {widgetId}");
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Library] Could not save {manifestId}: {ex.Message}");
        }
    }

    /// <summary>The saved widgets, newest first, for the drawer.</summary>
    public static IReadOnlyList<Entry> List()
    {
        var entries = new List<Entry>();
        if (!Directory.Exists(Folder))
        {
            return entries;
        }

        foreach (FileInfo file in new DirectoryInfo(Folder).GetFiles("*" + Extension).OrderByDescending(f => f.LastWriteTimeUtc))
        {
            try
            {
                using ZipArchive zip = ZipFile.OpenRead(file.FullName);
                ZipArchiveEntry? manifest = zip.Entries.FirstOrDefault(e =>
                    string.Equals(Path.GetFileName(e.FullName), "manifest.json", StringComparison.OrdinalIgnoreCase));
                if (manifest is null || manifest.Length > 2 * 1024 * 1024)
                {
                    continue;
                }

                using var reader = new StreamReader(manifest.Open(), Encoding.UTF8);
                if (ReadSummary(reader.ReadToEnd(), file.FullName) is { } entry)
                {
                    entries.Add(entry);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                App.Log($"[DeskOS.Library] Skipped {file.Name}: {ex.Message}");
            }
        }

        return entries;
    }

    /// <summary>Name, description and icon from a manifest; placeholders like ${$i18n.x} fall back to the id.</summary>
    public static Entry? ReadSummary(string manifestJson, string packagePath)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(manifestJson);
            JsonElement root = doc.RootElement;
            string id = Text(root, "id");
            if (id.Length == 0)
            {
                return null;
            }

            string name = Text(root, "name");
            string description = Text(root, "description");
            return new Entry(
                id,
                name.Length == 0 || name.Contains("${", StringComparison.Ordinal) ? id : name,
                description.Contains("${", StringComparison.Ordinal) ? string.Empty : description,
                Text(root, "icon"),
                packagePath);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? string.Empty).Trim() : string.Empty;
}
