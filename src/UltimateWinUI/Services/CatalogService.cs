using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using UltimateWinUI.Models;

namespace UltimateWinUI.Services;

public static class CatalogService
{
    public static CatalogDoc? Catalog { get; private set; }

    public static CatalogDoc Load()
    {
        if (Catalog != null) return Catalog;
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "tweaks.json");

        CatalogDoc? doc;
        try
        {
            doc = JsonSerializer.Deserialize<CatalogDoc>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // There is no useful fallback for a missing or unreadable
            // catalog, so say plainly what is broken and what fixes it
            // instead of letting a bare IO or JSON exception surface.
            throw new InvalidOperationException(
                $"UltimateWinUI cannot read its tweak catalog at {path}: {ex.Message} " +
                "Reinstalling the app restores the file.", ex);
        }

        Validate(doc, path);
        foreach (var cat in doc!.Categories)
            foreach (var tweak in cat.Tweaks)
                tweak.Parent = cat;
        Catalog = doc;
        return doc;
    }

    /// <summary>
    /// The model types declare their lists non-nullable, but the JSON
    /// deserializer will happily overwrite an initialized list with an
    /// explicit null from the file. Without this check a damaged catalog
    /// loads "successfully" and then throws a NullReferenceException from
    /// whichever page happens to touch the null first, which tells the
    /// user nothing. Check the whole shape once, here, and name the file.
    /// </summary>
    private static void Validate(CatalogDoc? doc, string path)
    {
        string? problem = null;
        if (doc == null) problem = "the file does not contain a catalog object";
        else if (doc.Categories == null || doc.Categories.Count == 0) problem = "it lists no categories";
        else
        {
            foreach (var cat in doc.Categories)
            {
                if (cat == null) { problem = "a category entry is null"; break; }
                if (cat.Tweaks == null) { problem = $"category \"{cat.Name}\" has no tweak list"; break; }
                foreach (var tweak in cat.Tweaks)
                {
                    if (tweak == null) { problem = $"category \"{cat.Name}\" contains a null tweak"; break; }
                    if (tweak.Options == null) { problem = $"tweak \"{tweak.Id}\" has no option list"; break; }
                    foreach (var option in tweak.Options)
                    {
                        if (option == null) { problem = $"tweak \"{tweak.Id}\" contains a null option"; break; }
                        // Signature, Deletes and Inputs are optional in the
                        // catalog format, so null is fine for them. A list
                        // that is present but holds nulls is not.
                        if (HasNull(option.Signature) || HasNull(option.Deletes) || HasNull(option.Inputs))
                        {
                            problem = $"option \"{option.Label}\" of tweak \"{tweak.Id}\" contains a null entry";
                            break;
                        }
                    }
                    if (problem != null) break;
                }
                if (problem != null) break;
            }
        }

        if (problem != null)
            throw new InvalidOperationException(
                $"The tweak catalog at {path} is damaged: {problem}. " +
                "Reinstalling the app restores the file.");
    }

    private static bool HasNull<T>(List<T>? list) where T : class
    {
        if (list == null) return false;
        foreach (var item in list)
            if (item == null) return true;
        return false;
    }

    public static string DataDir
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "UltimateWinUI");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
}

/// <summary>
/// Where persistence problems go to be seen. Settings and state load
/// before the log service exists, and a save that fails silently looks
/// exactly like a save that worked until the next launch forgets
/// everything. Problems reported before the log is up are buffered here
/// and replayed into it when <see cref="LogService"/> registers itself.
/// </summary>
internal static class PersistenceLog
{
    private const int MaxBuffered = 50;
    private static readonly object Sync = new();
    private static readonly Queue<string> Buffered = new();
    private static Action<string>? _sink;

    public static void Report(string message)
    {
        Action<string>? sink;
        lock (Sync)
        {
            sink = _sink;
            if (sink == null)
            {
                if (Buffered.Count < MaxBuffered) Buffered.Enqueue(message);
                return;
            }
        }
        sink(message);
    }

    public static void RegisterSink(Action<string> sink)
    {
        List<string> replay;
        lock (Sync)
        {
            _sink = sink;
            replay = new List<string>(Buffered);
            Buffered.Clear();
        }
        foreach (var message in replay) sink(message);
    }
}

/// <summary>
/// JSON file reads and writes that survive a crash in the middle.
/// Writes go to a temporary file in the same directory, get flushed to
/// disk, and then replace the target in one move, so the target is never
/// a half-written file. A file that is corrupt anyway (edited by hand,
/// truncated by something else, written by an older build that did not
/// write atomically) is renamed aside instead of being silently treated
/// as empty and then overwritten by the next save.
/// </summary>
internal static class JsonFile
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>
    /// Reads <paramref name="path"/> as <typeparamref name="T"/>. Returns
    /// false when the file is missing, unreadable, or corrupt; corrupt
    /// files are quarantined and every failure except "missing" is logged.
    /// </summary>
    public static bool TryRead<T>(string path, string what, out T? value) where T : class
    {
        value = null;
        if (!File.Exists(path)) return false;

        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Locked or unreadable right now is not the same as corrupt,
            // so the file stays where it is. A later save may still
            // replace it, which the log line at least makes visible.
            PersistenceLog.Report($"Could not read {what} ({path}): {ex.Message} Continuing with defaults.");
            return false;
        }

        try { value = JsonSerializer.Deserialize<T>(text); }
        catch (JsonException ex)
        {
            Quarantine(path, what, ex.Message);
            return false;
        }

        if (value == null)
        {
            Quarantine(path, what, "the file contains JSON null instead of an object");
            return false;
        }
        return true;
    }

    private static void Quarantine(string path, string what, string reason)
    {
        var aside = $"{path}.bad-{DateTime.Now:yyyyMMddHHmmss}";
        if (File.Exists(aside)) aside += "-" + Guid.NewGuid().ToString("N")[..6];
        try
        {
            File.Move(path, aside);
            PersistenceLog.Report(
                $"{what} was corrupt ({reason}). The damaged file was kept as {aside} " +
                "and the app continued with defaults.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PersistenceLog.Report(
                $"{what} was corrupt ({reason}) and could not be renamed aside: {ex.Message} " +
                "The app continued with defaults, and the next save will replace the damaged file.");
        }
    }

    public static void Write<T>(string path, string what, T value)
    {
        // Same directory as the target, so the final move is a rename on
        // one volume and cannot degrade into a copy that a crash could
        // leave half done. The random suffix keeps two writers (or a
        // leftover from a crashed write) from sharing a temp file.
        var temp = $"{path}.tmp-{Guid.NewGuid():N}";
        try
        {
            var text = JsonSerializer.Serialize(value, Indented);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 4096, leaveOpen: true))
                    writer.Write(text);
                // Flush to the disk, not just to the OS cache, so a power
                // loss right after the move cannot leave an empty target.
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            // Still non-fatal, but no longer silent: the user changed a
            // setting or applied a tweak and deserves a log line saying
            // it was not remembered.
            PersistenceLog.Report($"Could not save {what} ({path}): {ex.Message}");
            try { File.Delete(temp); } catch { /* best effort */ }
        }
    }
}

/// <summary>Small user settings, persisted as JSON in the data dir.</summary>
public sealed class AppSettings
{
    public bool CreateRestorePointBeforeApply { get; set; } = false;
    public bool ConfirmAdvanced { get; set; } = true;
    public string Theme { get; set; } = "System"; // System | Light | Dark
    public int? SettingsVersion { get; set; }

    private static string FilePath => Path.Combine(CatalogService.DataDir, "settings.json");

    // The consent-critical flags (ConfirmAdvanced,
    // CreateRestorePointBeforeApply) are stored separately, next to the
    // installed executable, where only administrators can write (the app
    // always runs elevated). settings.json lives in the per-user data
    // directory, where any process running as the user could flip
    // ConfirmAdvanced off and silently remove the Advanced review
    // dialog; values found there are therefore never honored for these
    // two flags.
    private static string ConsentPath => Path.Combine(AppContext.BaseDirectory, "consent.json");

    private const int CurrentConsentVersion = 1;

    public sealed class ConsentFile
    {
        // 0 means the file predates versioning, which is how the field
        // reads back from consent files written before it existed. New
        // writes always stamp the current version, so a future format
        // change can tell what it is looking at instead of guessing from
        // which fields happen to be present. Known fields are honored
        // whatever the version says; a change that alters their meaning
        // needs new field names, not just a version bump.
        public int Version { get; set; }
        public bool ConfirmAdvanced { get; set; } = true;
        public bool CreateRestorePointBeforeApply { get; set; }
    }

    public static AppSettings Load()
    {
        var settings = JsonFile.TryRead<AppSettings>(FilePath, "settings.json", out var loaded)
            ? loaded!
            : new AppSettings { SettingsVersion = 2 };
        if (string.IsNullOrWhiteSpace(settings.Theme)) settings.Theme = "System";

        // Fail closed: the two consent flags start from their safe
        // defaults and are then taken from consent.json only.
        settings.ConfirmAdvanced = true;
        settings.CreateRestorePointBeforeApply = false;
        var consentLoaded = JsonFile.TryRead<ConsentFile>(ConsentPath, "consent.json", out var consent);
        if (consentLoaded)
        {
            settings.ConfirmAdvanced = consent!.ConfirmAdvanced;
            settings.CreateRestorePointBeforeApply = consent.CreateRestorePointBeforeApply;
        }

        if (!settings.SettingsVersion.HasValue || settings.SettingsVersion.Value < 2)
        {
            // Version 1 defaulted restore points on for every apply, and
            // that implicit default is what this migration turns off. It
            // must not touch a value that came from consent.json, though:
            // a consent file only exists because the user made a choice
            // in a build that already had one, and the old ordering
            // forced that explicit choice back off whenever settings.json
            // still looked old (restored profile, hand-edited file, a
            // settings save that failed), then saved over the consent
            // file so the choice was gone for good.
            if (!consentLoaded) settings.CreateRestorePointBeforeApply = false;
            settings.SettingsVersion = 2;
            settings.Save();
        }
        return settings;
    }

    public void Save()
    {
        JsonFile.Write(FilePath, "settings.json", this);
        // If this write fails the failure is logged, and Load still fails
        // closed without a readable consent file.
        JsonFile.Write(ConsentPath, "consent.json", new ConsentFile
        {
            Version = CurrentConsentVersion,
            ConfirmAdvanced = ConfirmAdvanced,
            CreateRestorePointBeforeApply = CreateRestorePointBeforeApply,
        });
    }
}

/// <summary>
/// Remembers which option the app last applied per tweak. This is the fallback
/// state source for tweaks whose state cannot be read back from the registry,
/// and it is what survives restarts.
/// </summary>
public sealed class StateStore
{
    public sealed class Record
    {
        public string OptionLabel { get; set; } = "";
        public DateTimeOffset AppliedUtc { get; set; }
    }

    private readonly Dictionary<string, Record> _records = new();
    private readonly object _sync = new();
    private static string FilePath => Path.Combine(CatalogService.DataDir, "state.json");

    public StateStore()
    {
        if (!JsonFile.TryRead<Dictionary<string, Record>>(FilePath, "state.json", out var loaded))
            return;
        // JSON can put a null where a Record belongs even though the type
        // says otherwise. Dropping those entries here keeps Get simple.
        foreach (var (tweakId, record) in loaded!)
            if (record != null) _records[tweakId] = record;
    }

    public Record? Get(string tweakId)
    {
        lock (_sync)
            return _records.TryGetValue(tweakId, out var record)
                ? new Record { OptionLabel = record.OptionLabel, AppliedUtc = record.AppliedUtc }
                : null;
    }

    public void Set(string tweakId, string optionLabel)
    {
        lock (_sync)
        {
            _records[tweakId] = new Record { OptionLabel = optionLabel, AppliedUtc = DateTimeOffset.UtcNow };
            Save();
        }
    }

    private void Save() => JsonFile.Write(FilePath, "state.json", _records);
}
