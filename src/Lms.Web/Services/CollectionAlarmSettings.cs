using System.Text.Json;

namespace Lms.Web.Services;

public sealed record CollectionAlarmPolicy(bool Muted = false);

/// <summary>App-wide mute for the human-verification sound of every collector (host beep and admin-tab beep).</summary>
public sealed class CollectionAlarmSettings
{
    private readonly string filePath;
    private readonly object sync = new();
    private CollectionAlarmPolicy? policy;

    public CollectionAlarmSettings(string filePath) => this.filePath = Path.GetFullPath(filePath);

    public bool Muted => Get().Muted;

    public CollectionAlarmPolicy Get()
    {
        lock (sync)
        {
            if (policy is not null) return policy;
            try
            {
                policy = File.Exists(filePath)
                    ? JsonSerializer.Deserialize<CollectionAlarmPolicy>(File.ReadAllText(filePath)) ?? new()
                    : new();
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
            {
                policy = new();
            }
            return policy;
        }
    }

    public void SetMuted(bool muted)
    {
        lock (sync)
        {
            var value = new CollectionAlarmPolicy(muted);
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            var next = filePath + ".next";
            File.WriteAllText(next, JsonSerializer.Serialize(value));
            File.Move(next, filePath, true);
            policy = value;
        }
    }
}
