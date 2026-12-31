using System.Text.Json;

namespace Lms.Web.Services;

/// <summary>One collectable license type of a state (Key is the source's own label) within a profession category.</summary>
public sealed record LicenseTypeDefinition(string Key, string Category, bool IsFirm = false, string? Label = null)
{
    public const string RealEstate = "Real estate";
    public string Display => Label ?? Key;
}

/// <summary>
/// Admin-chosen license types per state. A state with no saved choice collects every type its provider offers.
/// The choice is saved so it survives restarts, and providers read it when a run starts.
/// </summary>
public sealed class LicenseTypeSelection
{
    private readonly string filePath;
    private readonly object sync = new();
    private Dictionary<string, string[]>? chosen;

    public LicenseTypeSelection(string filePath) => this.filePath = Path.GetFullPath(filePath);

    /// <summary>Selected keys for the state, or null when every type is selected.</summary>
    public IReadOnlySet<string>? Selected(string state, IReadOnlyCollection<LicenseTypeDefinition> offered)
    {
        lock (sync)
        {
            if (!Load().TryGetValue(state, out var keys)) return null;
            var selected = offered.Select(type => type.Key).Where(key => keys.Contains(key, StringComparer.Ordinal))
                .ToHashSet(StringComparer.Ordinal);
            return selected.Count == offered.Count ? null : selected;
        }
    }

    public bool IsSelected(string state, LicenseTypeDefinition type, IReadOnlyCollection<LicenseTypeDefinition> offered) =>
        Selected(state, offered)?.Contains(type.Key) ?? true;

    public void Set(string state, IEnumerable<string> keys, IReadOnlyCollection<LicenseTypeDefinition> offered)
    {
        lock (sync)
        {
            var offeredKeys = offered.Select(type => type.Key).ToHashSet(StringComparer.Ordinal);
            var valid = keys.Where(offeredKeys.Contains).Distinct(StringComparer.Ordinal).ToArray();
            var next = new Dictionary<string, string[]>(Load(), StringComparer.OrdinalIgnoreCase);
            if (valid.Length == offeredKeys.Count) next.Remove(state);
            else next[state] = valid;
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            var pending = filePath + ".next";
            File.WriteAllText(pending, JsonSerializer.Serialize(next));
            File.Move(pending, filePath, true);
            chosen = next;
        }
    }

    private Dictionary<string, string[]> Load()
    {
        if (chosen is not null) return chosen;
        try
        {
            chosen = File.Exists(filePath)
                ? new(JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(filePath)) ?? [],
                    StringComparer.OrdinalIgnoreCase)
                : new(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            chosen = new(StringComparer.OrdinalIgnoreCase);
        }
        return chosen;
    }
}
