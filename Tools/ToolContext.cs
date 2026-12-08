namespace Rhodes.Core.Tools
{
    /// <summary>
    /// What a tool may need to know about the turn it runs in. Set by the chat loop at the start of each turn;
    /// it flows into every tool call of that turn and is null outside chats (heartbeat ticks, the workbench).
    /// </summary>
    public static class ToolContext
    {
        private static readonly AsyncLocal<string?> currentConversationId = new();

        private static readonly AsyncLocal<Func<Chat.ChatEvent, Task>?> emitEvent = new();

        private static readonly AsyncLocal<bool> isTestRun = new();

        private static readonly AsyncLocal<HashSet<string>?> readMemoryIds = new();

        private static readonly AsyncLocal<HashSet<string>?> viewedSkillNames = new();

        /// <summary>
        /// Skills skill_view showed her in this turn. skill_manage only changes a skill she has read this turn, so an update is
        /// built on its current text, not on a copy further up the chat. Null outside her own chat turn.
        /// </summary>
        public static HashSet<string>? ViewedSkillNames
        {
            get => viewedSkillNames.Value;
            set => viewedSkillNames.Value = value;
        }

        /// <summary>
        /// Ids of the memories search_memory showed her in this turn. update_memory and forget_memory only take these,
        /// like Claude's if_version: she can't change a memory she hasn't actually looked at this turn.
        /// Null outside her own chat turn (heartbeat, workbench, Little Handy), where nothing counts as read.
        /// </summary>
        public static HashSet<string>? ReadMemoryIds
        {
            get => readMemoryIds.Value;
            set => readMemoryIds.Value = value;
        }

        /// <summary>
        /// True while a behavior test runs: saves are simulated and nothing is consumed, so tests leave no trace.
        /// </summary>
        public static bool IsTestRun
        {
            get => isTestRun.Value;
            set => isTestRun.Value = value;
        }

        public static string? CurrentConversationId
        {
            get => currentConversationId.Value;
            set => currentConversationId.Value = value;
        }

        /// <summary>
        /// Sends an event to the open chat page (approval cards, Little Handy's steps). Null when no page is listening.
        /// </summary>
        public static Func<Chat.ChatEvent, Task>? EmitEvent
        {
            get => emitEvent.Value;
            set => emitEvent.Value = value;
        }
    }
}