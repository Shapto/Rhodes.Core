using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rhodes.Core.Approvals;
using Rhodes.Core.Skills;
using Rhodes.Core.Workspace;

namespace Rhodes.Core.Tools
{
    /// <summary>
    /// Reads one of her skills (a how-to guide for a kind of task), or one of its references/, templates/ or scripts/ files.
    /// Reading counts toward the skill's use on the skills page, and lets skill_manage change it this turn.
    /// </summary>
    public sealed class SkillViewTool : ICoreTool
    {
        private readonly SkillStore skillStore;

        public SkillViewTool(SkillStore skillStore)
        {
            this.skillStore = skillStore;
        }

        public string Name => "skill_view";

        public string Description =>
            "Read one of your skills (the how-to guides listed under \"Your skills\") before a task it covers, and follow it. " +
            "file reads one of its extra files instead, e.g. \"references/defs.md\". Read a skill this way before changing it with skill_manage.";

        public JsonObject ParametersSchema => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["name"] = new JsonObject { ["type"] = "string", ["description"] = "The skill's name, e.g. \"rimworld-xml-patches\"." },
                ["file"] = new JsonObject { ["type"] = "string", ["description"] = "Optional: one of its files, e.g. \"references/defs.md\"." },
            },
            ["required"] = new JsonArray("name"),
        };

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            var name = ToolArguments.GetRequiredString(arguments, "name").Trim().ToLowerInvariant();
            if (skillStore.Read(name) is not { } skill)
            {
                var available = skillStore.List().Select(skillInfo => skillInfo.Name).ToList();
                throw new ToolArgumentException(available.Count == 0 ? "You don't have any skills yet." : $"There's no skill \"{name}\". Your skills: {string.Join(", ", available)}.");
            }

            var filePath = ToolArguments.GetOptionalString(arguments, "file");
            if (!string.IsNullOrWhiteSpace(filePath))
            {
                var fileText = skillStore.ReadSupportFile(name, filePath) ?? throw new ToolArgumentException($"The skill \"{name}\" has no file \"{filePath}\".");
                ToolContext.ViewedSkillNames?.Add(name + "/" + filePath.Replace('\\', '/').Trim().TrimStart('/'));
                return Task.FromResult($"Skill {name}, file {filePath}:\n\n{fileText}");
            }

            ToolContext.ViewedSkillNames?.Add(name);
            skillStore.RecordView(name);
            var supportFiles = skillStore.List().FirstOrDefault(skillInfo => skillInfo.Name == name)?.SupportFiles ?? [];
            var filesLine = supportFiles.Count == 0 ? "" : $"\n\n(Its extra files, readable with file: {string.Join(", ", supportFiles)})";
            return Task.FromResult($"Skill {name} ({skill.Description}):\n\n{skill.Content}{filesLine}");
        }
    }

    /// <summary>
    /// Writes her skills: a new one (create), a new version of one she read this turn (update), or one of its support files
    /// (write_file). Shapto approves each change on the approval card, seeing the before/after.
    /// After hermes-agent's skill_manage (MIT), with its read-before-write rule.
    /// </summary>
    public sealed class SkillManageTool : ICoreTool, IApprovalRequired
    {
        private const string AlwaysKey = ".rhodes-skills";

        private readonly SkillStore skillStore;

        public SkillManageTool(SkillStore skillStore)
        {
            this.skillStore = skillStore;
        }

        public string Name => "skill_manage";

        public string Description =>
            "Write down how to do a kind of task, as one of your skills, so next time you start out knowing it. Use it when Shapto asks, " +
            "when he corrects how you did something (put the correction in the skill that covers it), or after you worked out a reusable way " +
            "through a tricky task. action create makes a new skill (name it for the kind of task, e.g. \"rimworld-xml-patches\", never for one " +
            "day's job); update replaces a skill's text (skill_view it first this turn and build on that); write_file adds a references/, " +
            "templates/ or scripts/ file to a skill. Keep skills short: rules, steps and pitfalls, not a story of the session. Shapto approves each change.";

        public JsonObject ParametersSchema => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("create", "update", "write_file") },
                ["name"] = new JsonObject { ["type"] = "string", ["description"] = "Lowercase letters, digits and dashes, e.g. \"rimworld-xml-patches\"." },
                ["description"] = new JsonObject { ["type"] = "string", ["description"] = "create/update: one line saying when to use the skill. Update keeps the old one when left out." },
                ["content"] = new JsonObject { ["type"] = "string", ["description"] = "create/update: the whole guide in markdown (no frontmatter). write_file: the file's text." },
                ["file_path"] = new JsonObject { ["type"] = "string", ["description"] = "write_file only: e.g. \"references/defs.md\" or \"scripts/check.sh\"." },
            },
            ["required"] = new JsonArray("action", "name", "content"),
        };

        public ApprovalRequest? DescribeApproval(JsonElement arguments)
        {
            try
            {
                var change = Prepare(arguments);
                return new ApprovalRequest(ApprovalCategories.Write, change.Title, TextDiff.Describe(change.OldText, change.NewText), AlwaysKey, "changes to her skills");
            }
            catch (ToolArgumentException)
            {
                return null;
            }
        }

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            var change = Prepare(arguments);
            try
            {
                if (change.FilePath is not null)
                {
                    skillStore.SaveSupportFile(change.Name, change.FilePath, change.NewText);
                    ToolContext.ViewedSkillNames?.Add(change.Name + "/" + change.FilePath);
                    return Task.FromResult($"Saved {change.FilePath} in the skill {change.Name}. Mention it in the skill's text (with update) so it gets used.");
                }

                skillStore.Save(change.Name, change.Description, change.NewText);
                ToolContext.ViewedSkillNames?.Add(change.Name);
                return Task.FromResult(change.OldText is null ? $"Created the skill {change.Name}. It's in your skills list from the next message on." : $"Updated the skill {change.Name}.");
            }
            catch (ArgumentException exception)
            {
                throw new ToolArgumentException(exception.Message);
            }
        }

        private (string Name, string Description, string? FilePath, string? OldText, string NewText, string Title) Prepare(JsonElement arguments)
        {
            var action = ToolArguments.GetRequiredString(arguments, "action").Trim().ToLowerInvariant();
            var name = ToolArguments.GetRequiredString(arguments, "name").Trim().ToLowerInvariant();
            var content = ToolArguments.GetOptionalString(arguments, "content") ?? throw new ToolArgumentException("Missing \"content\".");
            ToolArguments.RejectHistoryPlaceholder(content, "content");
            var existing = skillStore.Read(name);
            switch (action)
            {
                case "create":
                {
                    if (existing is not null)
                    {
                        throw new ToolArgumentException($"There's already a skill \"{name}\". skill_view it, then use update to change it.");
                    }

                    var description = ToolArguments.GetOptionalString(arguments, "description")?.Trim() ?? "";
                    Validate(name, description, content);
                    return (name, description, null, null, content.Trim(), "Create skill " + name);
                }

                case "update":
                {
                    if (existing is not { } currentSkill)
                    {
                        throw new ToolArgumentException($"There's no skill \"{name}\" to update. Use create for a new one.");
                    }

                    RequireViewed(name, $"Read the skill first with skill_view (name \"{name}\") in this turn, then send its whole new text based on what that shows.");
                    var description = ToolArguments.GetOptionalString(arguments, "description")?.Trim() is { Length: > 0 } newDescription ? newDescription : currentSkill.Description;
                    Validate(name, description, content);
                    return (name, description, null, currentSkill.Content, content.Trim(), "Update skill " + name);
                }

                case "write_file":
                {
                    if (existing is null)
                    {
                        throw new ToolArgumentException($"There's no skill \"{name}\" yet. Create it first.");
                    }

                    var filePath = ToolArguments.GetOptionalString(arguments, "file_path")?.Replace('\\', '/').Trim().TrimStart('/') ?? throw new ToolArgumentException("write_file needs file_path, e.g. \"references/defs.md\".");
                    if (filePath.Split('/')[0] is not ("references" or "templates" or "scripts") || filePath.Split('/').Any(part => part is "" or "." or ".."))
                    {
                        throw new ToolArgumentException("file_path has to be inside references/, templates/ or scripts/, e.g. \"references/defs.md\".");
                    }

                    var oldFileText = skillStore.ReadSupportFile(name, filePath);
                    if (oldFileText is not null)
                    {
                        RequireViewed(name + "/" + filePath, $"That file exists already. Read it first with skill_view (name \"{name}\", file \"{filePath}\") in this turn.");
                    }

                    if (content.Length > SkillStore.MaximumContentCharacters * 4)
                    {
                        throw new ToolArgumentException("That file is too long for a skill. Keep reference files under about 48,000 characters.");
                    }

                    return (name, existing.Value.Description, filePath, oldFileText, content, $"Skill {name}: write {filePath}");
                }

                default:
                    throw new ToolArgumentException("action has to be create, update or write_file.");
            }
        }

        private static void Validate(string name, string description, string content)
        {
            try
            {
                SkillStore.ValidateForSave(name, description, content);
            }
            catch (ArgumentException exception)
            {
                throw new ToolArgumentException(exception.Message);
            }
        }

        private static void RequireViewed(string key, string message)
        {
            if (ToolContext.ViewedSkillNames is { } viewedSkillNames && !viewedSkillNames.Contains(key))
            {
                throw new ToolArgumentException(message);
            }
        }
    }
}
