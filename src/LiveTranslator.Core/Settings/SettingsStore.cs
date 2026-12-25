using System.Text.Json;
using System.Text.Json.Serialization;

using LiveTranslator.Core.Models;

namespace LiveTranslator.Core.Settings;

/// <summary>Encrypts secrets at rest. The desktop app plugs in Windows DPAPI.</summary>
public interface ISecretProtector
{
    string Protect(string plaintext);

    /// <exception cref="Exception">The value cannot be decrypted (e.g. another Windows account).</exception>
    string Unprotect(string protectedValue);
}

public sealed class PlainTextProtector : ISecretProtector
{
    public string Protect(string plaintext) => plaintext;
    public string Unprotect(string protectedValue) => protectedValue;
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly ISecretProtector _protector;
    private readonly object _writeGate = new();
    private readonly Dictionary<string, string> _unreadableKeys = []; // profile id → the key as stored in the file

    public SettingsStore(string path, ISecretProtector protector)
    {
        Path = path;
        _protector = protector;
    }

    public string Path { get; }

    /// <summary>Set when the last <see cref="Load"/> found an unreadable file and moved it aside.</summary>
    public string? RecoveredBackupPath { get; private set; }

    /// <summary>
    /// Names of the profiles whose API key the last <see cref="Load"/> could not decrypt. Their key reads
    /// as empty, but the stored value stays in the file until a new key is entered, so it works again
    /// under the Windows account that encrypted it.
    /// </summary>
    public IReadOnlyList<string> UnreadableKeyProfiles { get; private set; } = [];

    public AppSettings Load()
    {
        RecoveredBackupPath = null;
        AppSettings settings;
        if (!File.Exists(Path))
        {
            settings = new AppSettings();
        }
        else
        {
            try
            {
                using var stream = File.Open(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                settings = JsonSerializer.Deserialize<AppSettings>(stream, Options) ?? new AppSettings();
            }
            catch (JsonException)
            {
                // Keep the broken file for the user instead of silently overwriting it.
                var backup = Path + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Move(Path, backup, overwrite: true);
                RecoveredBackupPath = backup;
                settings = new AppSettings();
            }
        }

        settings.Migrate();
        settings.Normalize();
        var unreadable = new List<string>();
        lock (_writeGate)
            _unreadableKeys.Clear();
        foreach (var profile in settings.Profiles)
        {
            if (string.IsNullOrEmpty(profile.ApiKey))
                continue;
            try
            {
                profile.ApiKey = _protector.Unprotect(profile.ApiKey);
            }
            catch (Exception)
            {
                // Encrypted for another account/machine: ask the user again, but do not lose the original.
                lock (_writeGate)
                    _unreadableKeys[profile.Id] = profile.ApiKey;
                unreadable.Add(profile.Name);
                profile.ApiKey = "";
            }
        }
        UnreadableKeyProfiles = unreadable;
        return settings;
    }

    /// <summary>Writes atomically (temp file + rename) so a crash never leaves a half-written file.</summary>
    public void Save(AppSettings settings)
    {
        var copy = Clone(settings);
        lock (_writeGate)
        {
            foreach (var profile in copy.Profiles)
            {
                if (!string.IsNullOrEmpty(profile.ApiKey))
                {
                    profile.ApiKey = _protector.Protect(profile.ApiKey);
                    _unreadableKeys.Remove(profile.Id); // replaced by the user
                }
                else if (_unreadableKeys.TryGetValue(profile.Id, out var stored))
                {
                    profile.ApiKey = stored;
                }
            }

            var dir = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var temp = Path + ".tmp";
            using (var stream = File.Create(temp))
                JsonSerializer.Serialize(stream, copy, Options);
            File.Move(temp, Path, overwrite: true);
        }
    }

    public static AppSettings Clone(AppSettings settings) =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.SerializeToUtf8Bytes(settings, Options), Options)!;
}
