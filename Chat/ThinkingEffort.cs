namespace Rhodes.Core.Chat;

/// <summary>
/// The reasoning effort Closure's requests ask for at each THINK level, sent as the standard reasoning_effort field
/// (and as a chat template setting, for templates that read it there). Models that support effort levels think more or
/// less with it (Inkling 2, Qwen3.8-Flash-Next, gpt-oss); the others ignore it. "default" sends nothing, for a server
/// that rejects the field. OFF never sends an effort: it turns thinking off. Changes on the home page apply at once.
/// </summary>
public sealed class ThinkingEffortSettings
{
    public const string DefaultChoice = "default";

    public const string LightSettingKey = "Chat:EffortLight";
    public const string FullSettingKey = "Chat:EffortFull";
    public const string CodeSettingKey = "Chat:EffortCode";

    public static readonly IReadOnlyList<string> Choices = [DefaultChoice, "minimal", "low", "medium", "high", "xhigh", "max"];

    public ThinkingEffortSettings(string? lightEffort, string? fullEffort, string? codeEffort)
    {
        Light = Parse(lightEffort, "low");
        Full = Parse(fullEffort, "high");
        Code = Parse(codeEffort, "high");
    }

    public string Light { get; private set; }

    public string Full { get; private set; }

    public string Code { get; private set; }

    /// <summary>
    /// The effort word for a level, or null when nothing should be sent (OFF, or a level set to "default").
    /// </summary>
    public string? ForLevel(ThinkingLevel thinkingLevel)
    {
        var effort = thinkingLevel switch
        {
            ThinkingLevel.Light => Light,
            ThinkingLevel.Full => Full,
            ThinkingLevel.Code => Code,
            _ => DefaultChoice,
        };
        return effort == DefaultChoice ? null : effort;
    }

    public void Set(string settingKey, string effortText)
    {
        switch (settingKey)
        {
            case LightSettingKey:
                Light = Parse(effortText, Light);
                break;
            case FullSettingKey:
                Full = Parse(effortText, Full);
                break;
            case CodeSettingKey:
                Code = Parse(effortText, Code);
                break;
        }
    }

    private static string Parse(string? effortText, string fallback)
    {
        var normalized = effortText?.Trim().ToLowerInvariant();
        return normalized is not null && Choices.Contains(normalized) ? normalized : fallback;
    }
}
