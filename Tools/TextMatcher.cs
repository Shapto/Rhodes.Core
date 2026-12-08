using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Rhodes.Core.Tools
{
    /// <summary>
    /// Where edit_file's old_text sits in a file. Start and Length are in the file's own text. Replacement is what goes there,
    /// already re-indented when the match was found by ignoring indentation. Strategy names how it was found ("exact" when
    /// nothing had to be forgiven). AlreadyApplied means old_text isn't there but new_text already is, exactly once.
    /// </summary>
    public sealed record TextMatch(int Start, int Length, string Replacement, string Strategy, bool AlreadyApplied = false);

    /// <summary>
    /// Finds edit_file's old_text in a file, forgiving the small drift a quantized model's copy has: line numbers copied
    /// from read_file, trailing spaces, look-alike characters (curly quotes, non-breaking spaces, dashes), shifted
    /// indentation and \n written as text. Every strategy still needs exactly one match, so an edit can't land in the wrong
    /// place. After hermes-agent's fuzzy_match (MIT) and alex's edit v2 (Apache-2.0).
    /// </summary>
    public static partial class TextMatcher
    {
        private const int MinimumAlreadyAppliedCharacters = 6;
        private const int HintContextLines = 2;
        private const int MaximumHintLines = 12;

        /// <summary>
        /// Finds old_text in fileText and works out its replacement. nearLine (1-based) picks between several matches: the one
        /// starting closest to it wins when it's the only closest. Throws ToolArgumentException, written for her, when old_text
        /// isn't there or is ambiguous; the message shows the nearest lines so she can copy them instead of re-reading the file.
        /// </summary>
        public static TextMatch Find(string fileText, string oldText, string newText, int? nearLine, string shownPath)
        {
            if (TryAllStrategies(fileText, oldText, newText, nearLine, shownPath) is { } match)
            {
                return match;
            }

            // Line numbers copied along from read_file ("    12 | code") or from an edit result ("12\tcode").
            if (StripLineNumbers(oldText) is { Length: > 0 } strippedOldText)
            {
                var strippedNewText = StripLineNumbers(newText) ?? newText;
                if (TryAllStrategies(fileText, strippedOldText, strippedNewText, nearLine, shownPath) is { } strippedMatch)
                {
                    return strippedMatch with { Strategy = "line numbers removed, " + strippedMatch.Strategy };
                }
            }

            // "\n" typed as two characters instead of a line break: a double-escaped JSON argument.
            if (!oldText.Contains('\n') && oldText.Contains("\\n", StringComparison.Ordinal))
            {
                var unescapedOldText = Unescape(oldText);
                var unescapedNewText = Unescape(newText);
                if (TryAllStrategies(fileText, unescapedOldText, unescapedNewText, nearLine, shownPath) is { } unescapedMatch)
                {
                    return unescapedMatch with { Strategy = "\\n read as line breaks, " + unescapedMatch.Strategy };
                }
            }

            // Not there, but what she meant to write already is: she's repeating an edit that landed.
            var trimmedNewText = newText.Trim();
            if (trimmedNewText.Length >= MinimumAlreadyAppliedCharacters && trimmedNewText != oldText.Trim())
            {
                var firstIndex = fileText.IndexOf(newText, StringComparison.Ordinal);
                if (firstIndex >= 0 && fileText.IndexOf(newText, firstIndex + 1, StringComparison.Ordinal) < 0)
                {
                    return new TextMatch(firstIndex, newText.Length, newText, "already applied", AlreadyApplied: true);
                }
            }

            var hint = BuildNearestLinesHint(fileText, oldText);
            throw new ToolArgumentException(hint.Length == 0
                ? "old_text isn't in the file. read_file the part you want to change and copy it from there (without the line numbers)."
                : $"old_text isn't in the file. The closest lines in {shownPath} are these (the numbers aren't part of the file):\n{hint}Copy the lines you want to change from here, without the numbers, and try again.");
        }

        private static TextMatch? TryAllStrategies(string fileText, string oldText, string newText, int? nearLine, string shownPath)
        {
            // 1. Exact.
            var exactStarts = FindAll(fileText, oldText);
            if (exactStarts.Count > 0)
            {
                var start = PickOne(exactStarts, fileText, nearLine, "exact", shownPath);
                return new TextMatch(start, oldText.Length, newText, "exact");
            }

            // 2. Look-alike characters, one for one, so positions in the normalized text are positions in the file.
            var normalizedFile = NormalizeLookAlikes(fileText);
            var normalizedOld = NormalizeLookAlikes(oldText);
            if (normalizedOld != oldText || normalizedFile != fileText)
            {
                var lookAlikeStarts = FindAll(normalizedFile, normalizedOld);
                if (lookAlikeStarts.Count > 0)
                {
                    var start = PickOne(lookAlikeStarts, fileText, nearLine, "look-alike characters", shownPath);
                    return new TextMatch(start, oldText.Length, newText, "look-alike characters (curly quotes, dashes or special spaces) treated as plain ones");
                }
            }

            // 3–5. Whole lines: trailing spaces, then look-alikes, then indentation.
            return TryLineStrategy(fileText, oldText, newText, nearLine, shownPath, "trailing spaces ignored", line => line.TrimEnd(), reindent: false)
                ?? TryLineStrategy(fileText, oldText, newText, nearLine, shownPath, "trailing spaces and look-alike characters ignored", line => NormalizeLookAlikes(line).TrimEnd(), reindent: false)
                ?? TryLineStrategy(fileText, oldText, newText, nearLine, shownPath, "indentation ignored (new_text re-indented to match the file)", line => NormalizeLookAlikes(line).Trim(), reindent: true);
        }

        /// <summary>
        /// Compares old_text line by line against every same-sized window of the file's lines, after the same normalization on
        /// both sides. Blank lines at the edges of old_text are ignored. The match covers whole lines of the file.
        /// </summary>
        private static TextMatch? TryLineStrategy(string fileText, string oldText, string newText, int? nearLine, string shownPath, string strategyName, Func<string, string> normalizeLine, bool reindent)
        {
            var oldLines = SplitLines(oldText).ToList();
            while (oldLines.Count > 0 && oldLines[0].Trim().Length == 0)
            {
                oldLines.RemoveAt(0);
            }

            while (oldLines.Count > 0 && oldLines[^1].Trim().Length == 0)
            {
                oldLines.RemoveAt(oldLines.Count - 1);
            }

            if (oldLines.Count == 0)
            {
                return null;
            }

            var fileLines = SplitLinesWithPositions(fileText);
            var normalizedOldLines = oldLines.Select(normalizeLine).ToList();
            var normalizedFileLines = fileLines.Select(fileLine => normalizeLine(fileLine.Text)).ToList();
            var matchingFirstLines = new List<int>();
            for (var firstLine = 0; firstLine + oldLines.Count <= fileLines.Count; firstLine++)
            {
                var allEqual = true;
                for (var offset = 0; offset < oldLines.Count && allEqual; offset++)
                {
                    allEqual = normalizedFileLines[firstLine + offset] == normalizedOldLines[offset];
                }

                if (allEqual)
                {
                    matchingFirstLines.Add(firstLine);
                }
            }

            if (matchingFirstLines.Count == 0)
            {
                return null;
            }

            var matchStarts = matchingFirstLines.Select(lineIndex => fileLines[lineIndex].Start).ToList();
            var chosenStart = PickOne(matchStarts, fileText, nearLine, strategyName, shownPath);
            var chosenFirstLine = matchingFirstLines[matchStarts.IndexOf(chosenStart)];
            var lastLine = fileLines[chosenFirstLine + oldLines.Count - 1];
            var matchEnd = lastLine.Start + lastLine.Text.Length;
            var replacement = newText;
            if (reindent)
            {
                var fileIndent = LeadingWhitespace(fileLines[chosenFirstLine].Text);
                var oldIndent = LeadingWhitespace(oldLines[0]);
                replacement = Reindent(newText.Trim('\r', '\n'), oldIndent, fileIndent);
            }
            else
            {
                replacement = newText.Trim('\r', '\n');
            }

            return new TextMatch(chosenStart, matchEnd - chosenStart, replacement, strategyName);
        }

        /// <summary>
        /// Moves new_text's indentation from where old_text had it to where the file has it. Lines that don't start with the
        /// old indentation stay as they are.
        /// </summary>
        private static string Reindent(string newText, string oldIndent, string fileIndent)
        {
            if (oldIndent == fileIndent)
            {
                return newText;
            }

            var lineBreak = newText.Contains("\r\n") ? "\r\n" : "\n";
            var reindentedLines = SplitLines(newText)
                .Select(line => line.Trim().Length == 0 ? line : line.StartsWith(oldIndent, StringComparison.Ordinal) ? fileIndent + line[oldIndent.Length..] : line);
            return string.Join(lineBreak, reindentedLines);
        }

        private static int PickOne(IReadOnlyList<int> starts, string fileText, int? nearLine, string strategyName, string shownPath)
        {
            if (starts.Count == 1)
            {
                return starts[0];
            }

            var lineNumbers = starts.Select(start => LineNumberAt(fileText, start)).ToList();
            if (nearLine is { } wantedLine)
            {
                var distances = lineNumbers.Select(lineNumber => Math.Abs(lineNumber - wantedLine)).ToList();
                var closestDistance = distances.Min();
                if (distances.Count(distance => distance == closestDistance) == 1)
                {
                    return starts[distances.IndexOf(closestDistance)];
                }
            }

            var where = string.Join(", ", lineNumbers.Take(8).Select(lineNumber => lineNumber.ToString(CultureInfo.InvariantCulture)));
            throw new ToolArgumentException($"old_text appears {starts.Count} times in {shownPath} ({strategyName}), starting at lines {where}. Include a line or two around it so it's unique, or pass near_line with the line number of the one you mean.");
        }

        private static List<int> FindAll(string text, string part)
        {
            var starts = new List<int>();
            if (part.Length == 0)
            {
                return starts;
            }

            var searchFrom = 0;
            while (searchFrom <= text.Length - part.Length)
            {
                var foundAt = text.IndexOf(part, searchFrom, StringComparison.Ordinal);
                if (foundAt < 0)
                {
                    break;
                }

                starts.Add(foundAt);
                searchFrom = foundAt + 1;
            }

            return starts;
        }

        /// <summary>
        /// Swaps characters models write instead of plain ASCII for the plain ones, one character for one, so every index
        /// in the result is the same index in the original.
        /// </summary>
        private static string NormalizeLookAlikes(string text)
        {
            var builder = new StringBuilder(text.Length);
            foreach (var character in text)
            {
                builder.Append(character switch
                {
                    '‘' or '’' or '‚' or '‛' or '′' => '\'',
                    '“' or '”' or '„' or '‟' or '″' => '"',
                    '‐' or '‑' or '‒' or '–' or '—' or '―' or '−' => '-',
                    ' ' or ' ' or ' ' or ' ' or ' ' or ' ' or ' ' or '　' => ' ',
                    _ => character,
                });
            }

            return builder.ToString();
        }

        /// <summary>
        /// old_text without line-number prefixes, when every non-blank line has one; null when it doesn't look numbered.
        /// </summary>
        private static string? StripLineNumbers(string text)
        {
            var lines = SplitLines(text).ToList();
            var nonBlankLines = lines.Where(line => line.Trim().Length > 0).ToList();
            if (nonBlankLines.Count == 0)
            {
                return null;
            }

            var pattern = nonBlankLines.All(line => ReadFilePrefixPattern().IsMatch(line)) ? ReadFilePrefixPattern() : nonBlankLines.All(line => TabPrefixPattern().IsMatch(line)) ? TabPrefixPattern() : null;
            if (pattern is null)
            {
                return null;
            }

            var lineBreak = text.Contains("\r\n") ? "\r\n" : "\n";
            return string.Join(lineBreak, lines.Select(line => line.Trim().Length == 0 ? line : pattern.Replace(line, "", 1)));
        }

        private static string Unescape(string text)
        {
            return text.Replace("\\r\\n", "\n", StringComparison.Ordinal).Replace("\\n", "\n", StringComparison.Ordinal).Replace("\\t", "\t", StringComparison.Ordinal).Replace("\\\"", "\"", StringComparison.Ordinal);
        }

        /// <summary>
        /// The file's lines most like old_text, numbered: the stretch of old_text's length whose lines share the most with it.
        /// Empty when nothing in the file is close.
        /// </summary>
        private static string BuildNearestLinesHint(string fileText, string oldText)
        {
            var oldLines = SplitLines(StripLineNumbers(oldText) ?? oldText)
                .Select(line => NormalizeLookAlikes(line).Trim())
                .Where(line => line.Length > 0)
                .ToList();
            var fileLines = SplitLines(fileText).ToList();
            if (oldLines.Count == 0 || fileLines.Count == 0)
            {
                return "";
            }

            var normalizedFileLines = fileLines.Select(line => NormalizeLookAlikes(line).Trim()).ToList();
            var bestScore = 0.0;
            var bestLine = -1;
            for (var lineIndex = 0; lineIndex < fileLines.Count; lineIndex++)
            {
                if (normalizedFileLines[lineIndex].Length == 0)
                {
                    continue;
                }

                var score = 0.0;
                for (var offset = 0; offset < oldLines.Count && lineIndex + offset < fileLines.Count; offset++)
                {
                    score += Similarity(normalizedFileLines[lineIndex + offset], oldLines[offset]);
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestLine = lineIndex;
                }
            }

            // Under about half a line's worth of likeness in total, the "closest" lines are just noise.
            if (bestLine < 0 || bestScore / oldLines.Count < 0.35)
            {
                return "";
            }

            var firstShown = Math.Max(0, bestLine - HintContextLines);
            var lastShown = Math.Min(fileLines.Count - 1, Math.Min(bestLine + oldLines.Count - 1 + HintContextLines, firstShown + MaximumHintLines - 1));
            var builder = new StringBuilder();
            for (var lineIndex = firstShown; lineIndex <= lastShown; lineIndex++)
            {
                builder.Append((lineIndex + 1).ToString(CultureInfo.InvariantCulture).PadLeft(6)).Append(" | ").Append(fileLines[lineIndex]).Append('\n');
            }

            return builder.ToString();
        }

        /// <summary>
        /// Dice coefficient over character pairs: 1 for equal lines, near 0 for unrelated ones.
        /// </summary>
        private static double Similarity(string firstText, string secondText)
        {
            if (firstText == secondText)
            {
                return 1;
            }

            if (firstText.Length < 2 || secondText.Length < 2)
            {
                return 0;
            }

            var firstPairs = new Dictionary<int, int>();
            for (var index = 0; index < firstText.Length - 1; index++)
            {
                var pairKey = (firstText[index] << 16) | firstText[index + 1];
                firstPairs[pairKey] = firstPairs.GetValueOrDefault(pairKey) + 1;
            }

            var sharedPairs = 0;
            for (var index = 0; index < secondText.Length - 1; index++)
            {
                var pairKey = (secondText[index] << 16) | secondText[index + 1];
                if (firstPairs.TryGetValue(pairKey, out var count) && count > 0)
                {
                    firstPairs[pairKey] = count - 1;
                    sharedPairs++;
                }
            }

            return 2.0 * sharedPairs / (firstText.Length - 1 + secondText.Length - 1);
        }

        public static int LineNumberAt(string text, int index)
        {
            var lineNumber = 1;
            for (var position = 0; position < index && position < text.Length; position++)
            {
                if (text[position] == '\n')
                {
                    lineNumber++;
                }
            }

            return lineNumber;
        }

        private static string LeadingWhitespace(string line)
        {
            var length = 0;
            while (length < line.Length && line[length] is ' ' or '\t')
            {
                length++;
            }

            return line[..length];
        }

        private static IEnumerable<string> SplitLines(string text)
        {
            return text.Replace("\r\n", "\n").Split('\n');
        }

        /// <summary>
        /// The file's lines without their line breaks, each with where it starts in the file.
        /// </summary>
        private static List<(int Start, string Text)> SplitLinesWithPositions(string text)
        {
            var lines = new List<(int Start, string Text)>();
            var lineStart = 0;
            for (var position = 0; position <= text.Length; position++)
            {
                if (position == text.Length || text[position] == '\n')
                {
                    var lineEnd = position > lineStart && text[position - 1] == '\r' ? position - 1 : position;
                    lines.Add((lineStart, text[lineStart..lineEnd]));
                    lineStart = position + 1;
                }
            }

            return lines;
        }

        [GeneratedRegex(@"^\s*\d+ \| ?")]
        private static partial Regex ReadFilePrefixPattern();

        [GeneratedRegex(@"^\d+\t")]
        private static partial Regex TabPrefixPattern();
    }
}
