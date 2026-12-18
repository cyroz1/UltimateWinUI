using System;
using System.Collections.Generic;
using Microsoft.Win32;
using UltimateWinUI.Models;

namespace UltimateWinUI.Services;

/// <summary>
/// Live state detection. For every tweak whose options carry registry
/// signatures (extracted from the scripts by tools/catalog_gen.py), the
/// detector reads the current registry values and scores each option:
///
///   - an option matches only when every signature value can be read and
///     equals the live value (a "deleted" entry matches when the value is
///     confirmed absent)
///   - only a complete signature can produce "Detected". Most options
///     change more than the registry values the generator could read out
///     of them (a .reg file, a service, removed app packages), and a
///     partial match on one of those says nothing about the rest.
///   - the option with a full match and the most signature entries wins
///   - tied full matches are ambiguous and are not reported as detected
///
/// Otherwise the tweak keeps whatever the StateStore last applied, with
/// one exception: when the saved option has a complete signature and the
/// live registry doesn't match it, the saved record is known to be wrong
/// (someone changed it back, or Windows did), so the state is Unknown
/// rather than a stale claim.
/// </summary>
public static class Detector
{
    public static void Detect(Tweak tweak, StateStore store)
    {
        Detect(tweak, store, null);
    }

    private static void Detect(
        Tweak tweak,
        StateStore store,
        Dictionary<string, RegistryReadResult>? readCache)
    {
        TweakOption? best = null;
        var bestScore = 0;
        var bestIsAmbiguous = false;

        foreach (var option in tweak.ChoiceOptions)
        {
            if (!option.SignatureComplete || !OptionMatches(option, readCache))
                continue;
            var entries = (option.Signature?.Count ?? 0) + (option.Deletes?.Count ?? 0);
            if (entries > bestScore)
            {
                best = option;
                bestScore = entries;
                bestIsAmbiguous = false;
            }
            else if (entries == bestScore)
            {
                bestIsAmbiguous = true;
            }
        }

        if (best != null && !bestIsAmbiguous)
        {
            tweak.CurrentOptionLabel = best.Label;
            tweak.CurrentSource = StateSource.Detected;
            return;
        }

        var record = store.Get(tweak.Id);
        var saved = record == null
            ? null
            : tweak.ChoiceOptions.Find(o =>
                string.Equals(o.Label, record.OptionLabel, StringComparison.Ordinal));
        // A complete signature that doesn't match is evidence, and it
        // outranks the app's own memory of what it once applied.
        if (saved != null && !(saved.SignatureComplete && !OptionMatches(saved, readCache)))
        {
            tweak.CurrentOptionLabel = saved.Label;
            tweak.CurrentSource = StateSource.Applied;
        }
        else
        {
            tweak.CurrentOptionLabel = null;
            tweak.CurrentSource = StateSource.Unknown;
        }
    }

    /// <summary>
    /// Every signature value readable and equal to the live registry.
    /// False when the option has no signature at all: there's nothing to
    /// verify against, which isn't the same as verified.
    /// </summary>
    public static bool OptionMatches(TweakOption option) => OptionMatches(option, null);

    private static bool OptionMatches(
        TweakOption option, Dictionary<string, RegistryReadResult>? readCache)
    {
        var entries = 0;
        if (option.Signature != null)
            foreach (var sig in option.Signature)
            {
                entries++;
                if (sig == null || !ValueMatches(sig, readCache)) return false;
            }
        if (option.Deletes != null)
            foreach (var del in option.Deletes)
            {
                entries++;
                if (del == null ||
                    ReadValue(del.Key, del.Name, readCache).State != RegistryReadState.Missing)
                    return false;
            }
        return entries > 0;
    }

    public static void DetectAll(CatalogDoc catalog, StateStore store)
    {
        // Many tweaks share signatures (for example, mouse settings). Read each
        // registry value once during a full pass instead of reopening it for
        // every matching option.
        var readCache = new Dictionary<string, RegistryReadResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var cat in catalog.Categories)
            foreach (var tweak in cat.Tweaks)
                Detect(tweak, store, readCache);
    }

    private static bool ValueMatches(SigEntry sig, Dictionary<string, RegistryReadResult>? readCache)
    {
        var result = ReadValue(sig.Key, sig.Name, readCache);
        if (sig.Kind == "deleted") return result.State == RegistryReadState.Missing;
        if (result.State != RegistryReadState.Found) return false;

        if (sig.Kind == "dword")
        {
            var expected = ToDword(sig.Value);
            var actual = ToDword(result.Value);
            return expected.HasValue && actual.HasValue && expected == actual;
        }
        if (sig.Kind == "qword")
        {
            var expected = ToQword(sig.Value);
            var actual = ToQword(result.Value);
            return expected.HasValue && actual.HasValue && expected == actual;
        }

        if (sig.Kind == "binary" && result.Value is byte[] bytes)
            return string.Equals(Convert.ToHexString(bytes), ToStringValue(sig.Value), StringComparison.OrdinalIgnoreCase);

        return sig.Kind == "string" && result.Value is string live &&
               string.Equals(live, ToStringValue(sig.Value), StringComparison.OrdinalIgnoreCase);
    }

    private static uint? ToDword(object? value) => value switch
    {
        null => null,
        int i => unchecked((uint)i),
        uint u => u,
        System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.Number && je.TryGetUInt32(out var n) => n,
        _ => null,
    };

    private static ulong? ToQword(object? value) => value switch
    {
        null => null,
        long l => unchecked((ulong)l),
        ulong u => u,
        System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.Number && je.TryGetUInt64(out var n) => n,
        _ => null,
    };

    private static string? ToStringValue(object? value) => value switch
    {
        string s => s,
        System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.String => je.GetString(),
        _ => null,
    };

    private enum RegistryReadState
    {
        Missing,
        Found,
        Unavailable,
    }

    private readonly record struct RegistryReadResult(RegistryReadState State, object? Value = null);

    private static RegistryReadResult ReadValue(
        string fullKeyPath,
        string valueName,
        Dictionary<string, RegistryReadResult>? readCache)
    {
        if (readCache == null)
            return ReadValueUncached(fullKeyPath, valueName);

        var cacheKey = fullKeyPath + "\0" + valueName;
        if (readCache.TryGetValue(cacheKey, out var cached))
            return cached;

        var result = ReadValueUncached(fullKeyPath, valueName);
        readCache[cacheKey] = result;
        return result;
    }

    private static RegistryReadResult ReadValueUncached(string fullKeyPath, string valueName)
    {
        try
        {
            if (!TrySplitKey(fullKeyPath, out var hive, out var subKey))
                return new RegistryReadResult(RegistryReadState.Unavailable);

            using var key = hive.OpenSubKey(subKey, writable: false);
            if (key == null)
                return new RegistryReadResult(RegistryReadState.Missing);

            var valueExists = Array.Exists(key.GetValueNames(), name =>
                string.Equals(name, valueName, StringComparison.OrdinalIgnoreCase));
            if (!valueExists)
                return new RegistryReadResult(RegistryReadState.Missing);

            var value = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            return value == null
                ? new RegistryReadResult(RegistryReadState.Unavailable)
                : new RegistryReadResult(RegistryReadState.Found, value);
        }
        catch
        {
            return new RegistryReadResult(RegistryReadState.Unavailable);
        }
    }

    private static bool TrySplitKey(string path, out RegistryKey hive, out string subKey)
    {
        var normalized = path.Trim();
        if (normalized.StartsWith("Registry::", StringComparison.OrdinalIgnoreCase))
            normalized = normalized["Registry::".Length..];

        var separator = normalized.IndexOf('\\');
        var root = separator >= 0 ? normalized[..separator] : normalized;
        if (root.EndsWith(':'))
            root = root[..^1];
        subKey = separator >= 0 ? normalized[(separator + 1)..] : "";

        var matchedHive = root.ToUpperInvariant() switch
        {
            "HKLM" or "HKEY_LOCAL_MACHINE" => Registry.LocalMachine,
            "HKCU" or "HKEY_CURRENT_USER" => Registry.CurrentUser,
            "HKCR" or "HKEY_CLASSES_ROOT" => Registry.ClassesRoot,
            "HKU" or "HKEY_USERS" => Registry.Users,
            "HKCC" or "HKEY_CURRENT_CONFIG" => Registry.CurrentConfig,
            _ => null,
        };

        if (matchedHive == null)
        {
            hive = null!;
            subKey = "";
            return false;
        }

        hive = matchedHive;
        return true;
    }
}
