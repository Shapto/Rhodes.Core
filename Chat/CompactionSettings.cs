using System.Globalization;

namespace Rhodes.Core.Chat;

/// <summary>
/// When compaction between turns starts and how far down it shrinks the chat, as percentages of the context.
/// A later start and a higher target keep more of the chat word for word; a lower target leaves more room for the next turn.
/// Changes on the home page apply at once.
/// </summary>
public sealed class CompactionSettings
{
    public const string StartSettingKey = "Chat:CompactionStartPercent";
    public const string TargetSettingKey = "Chat:CompactionTargetPercent";

    private const double LowestStartPercent = 50;
    // Above this a turn could start with too little room before ChatLoop takes her tools away (at 75%).
    private const double HighestStartPercent = 70;
    private const double LowestTargetPercent = 20;
    private const double MinimumGapPercent = 10;

    private double startPercent = 70;
    private double requestedTargetPercent = 50;

    public CompactionSettings(string? startPercentText, string? targetPercentText)
    {
        Set(StartSettingKey, startPercentText);
        Set(TargetSettingKey, targetPercentText);
    }

    /// <summary>
    /// Compaction runs after a turn that left the chat above this share of the context.
    /// </summary>
    public double StartFraction => startPercent / 100;

    /// <summary>
    /// Compaction collapses and summarizes until the chat is below this share of the context.
    /// </summary>
    /// <remarks>
    /// The target always stays at least 10 points below the start, or every turn would compact again.
    /// </remarks>
    public double TargetFraction => Math.Min(requestedTargetPercent, startPercent - MinimumGapPercent) / 100;

    public void Set(string settingKey, string? percentText)
    {
        if (!double.TryParse(percentText, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent))
        {
            return;
        }

        switch (settingKey)
        {
            case StartSettingKey:
                startPercent = Math.Clamp(percent, LowestStartPercent, HighestStartPercent);
                break;
            case TargetSettingKey:
                requestedTargetPercent = Math.Clamp(percent, LowestTargetPercent, HighestStartPercent - MinimumGapPercent);
                break;
        }
    }
}
