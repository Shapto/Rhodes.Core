namespace Rhodes.Core.Chat;

/// <summary>
/// Whether her earlier reasoning goes back to the model with the rest of the chat, instead of only within the turn that
/// wrote it. With it on, every request asks the chat template to keep earlier thinking (chat_template_kwargs
/// preserve_thinking, which Qwen4's template reads), and her reasoning on visible messages is sent along. She keeps the
/// "why" behind earlier tool calls, and the prompt only ever grows at the end, so llama-server's cache stays warm across
/// turns instead of re-reading the last turn once its thinking is dropped. The cost: the chat fills up faster, so
/// compaction comes sooner. Reasoning on messages whose tool results are collapsed is never sent. A template that doesn't
/// know preserve_thinking ignores it and drops the old thinking itself, so nothing breaks on other models.
/// After alex's full-think replay (Apache-2.0). Set from Chat:KeepReasoning; the home page changes it live.
/// </summary>
public static class ReasoningReplay
{
    public const string SettingKey = "Chat:KeepReasoning";

    public static bool Enabled { get; set; } = true;

    public static void Set(string? settingText)
    {
        if (bool.TryParse(settingText, out var enabled))
        {
            Enabled = enabled;
        }
    }
}
