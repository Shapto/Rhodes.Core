using System.Text.Json;

namespace Rhodes.Core.Scratch;

/// <summary>
/// One saved scratch-chat character: its system prompt and the sampling it starts with.
/// Thinking is "off", "light" or "full".
/// </summary>
public sealed record ScratchPersona(string Name, string SystemPrompt, double Temperature, string Thinking);

/// <summary>
/// The scratch chat's saved personas, kept in Data/scratch-personas.json. They have nothing to do with Closure:
/// no memory, no tools, and her persona.md is never read or changed by them.
/// </summary>
public sealed class ScratchPersonaStore
{
    private static readonly JsonSerializerOptions FileJsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string filePath;
    private readonly Lock fileLock = new();

    public ScratchPersonaStore(string filePath)
    {
        this.filePath = filePath;
    }

    /// <summary>
    /// Every saved persona, sorted by name. A missing or broken file gives the starter set.
    /// </summary>
    public IReadOnlyList<ScratchPersona> List()
    {
        lock (fileLock)
        {
            return Load()
                .OrderBy(persona => persona.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>
    /// Saves a persona, replacing one with the same name. Returns an error text, or null when it was saved.
    /// </summary>
    public string? Save(ScratchPersona persona)
    {
        var trimmedName = persona.Name?.Trim() ?? "";
        if (trimmedName.Length is 0 or > 60)
        {
            return "Give the persona a name (up to 60 characters).";
        }

        var cleanPersona = persona with
        {
            Name = trimmedName,
            SystemPrompt = persona.SystemPrompt ?? "",
            Temperature = Math.Clamp(persona.Temperature, 0, 2),
            Thinking = ScratchThinking.Normalize(persona.Thinking),
        };
        lock (fileLock)
        {
            var personas = Load()
                .Where(existingPersona => !existingPersona.Name.Equals(trimmedName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            personas.Add(cleanPersona);
            Write(personas);
        }

        return null;
    }

    /// <summary>
    /// Removes a persona by name. Returns false when there was none.
    /// </summary>
    public bool Delete(string name)
    {
        lock (fileLock)
        {
            var personas = Load();
            var removedCount = personas.RemoveAll(persona => persona.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (removedCount == 0)
            {
                return false;
            }

            Write(personas);
            return true;
        }
    }

    private List<ScratchPersona> Load()
    {
        if (!File.Exists(filePath))
        {
            return CreateStarterPersonas();
        }

        try
        {
            return JsonSerializer.Deserialize<List<ScratchPersona>>(File.ReadAllText(filePath), FileJsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return CreateStarterPersonas();
        }
    }

    private void Write(List<ScratchPersona> personas)
    {
        // Written next to the real file first, so a crash mid-write never leaves half a file.
        var temporaryPath = filePath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(personas, FileJsonOptions));
        File.Move(temporaryPath, filePath, overwrite: true);
    }

    private static List<ScratchPersona> CreateStarterPersonas()
    {
        return
        [
            new ScratchPersona("Plain assistant", "You are a helpful assistant.", 0.7, ScratchThinking.Off),
            new ScratchPersona("Narrator", "You are the narrator of an interactive story. Describe the scene vividly, play every character except the user's, and end each reply at a moment where the user can act. Never decide what the user's character does or says.", 1.0, ScratchThinking.Off),
        ];
    }
}

/// <summary>
/// The thinking choices a scratch chat offers, and how they map to the core's thinking levels.
/// </summary>
public static class ScratchThinking
{
    public const string Off = "off";
    public const string Light = "light";
    public const string Full = "full";

    public static string Normalize(string? thinkingText)
    {
        var lowerText = thinkingText?.Trim().ToLowerInvariant();
        return lowerText is Light or Full ? lowerText : Off;
    }

    public static Chat.ThinkingLevel ToLevel(string? thinkingText)
    {
        return Normalize(thinkingText) switch
        {
            Light => Chat.ThinkingLevel.Light,
            Full => Chat.ThinkingLevel.Full,
            _ => Chat.ThinkingLevel.Off,
        };
    }
}
