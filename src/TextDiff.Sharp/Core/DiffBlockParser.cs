using System.Text.RegularExpressions;
using TextDiff.Exceptions;

namespace TextDiff.Core;

public class DiffBlockParser : IDiffBlockParser
{
    private static readonly Regex HunkHeader = new(
        @"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public IEnumerable<DiffBlock> Parse(string[] diffLines)
    {
        var isFileHeader = FindFileHeaders(diffLines);

        // Zero-based original-document line of the next context/removal line,
        // or null when the current hunk has no usable header.
        int? oldLine = null;

        var currentBlock = new DiffBlock();
        var isInChanges = false;
        var startedAfterYield = false;
        var seenFirstDiffHeader = false;

        for (int i = 0; i < diffLines.Length; i++)
        {
            var line = diffLines[i];

            // A "diff " line marks the start of a per-file section.
            // Stop after the first file to avoid applying unrelated file diffs.
            if (line.StartsWith("diff "))
            {
                if (seenFirstDiffHeader)
                {
                    // Second (or later) file section — stop here
                    break;
                }
                seenFirstDiffHeader = true;
                continue;
            }

            // Skip file headers (standard and git extended).
            // "--- " / "+++ " is ambiguous: removing "-- foo" also yields "--- foo".
            // FindFileHeaders resolves it using the line counts of the hunk header.
            if (isFileHeader[i] ||
                line.StartsWith("index ") ||
                line.StartsWith("old mode ") || line.StartsWith("new mode ") ||
                line.StartsWith("new file mode ") || line.StartsWith("deleted file mode ") ||
                line.StartsWith("similarity index ") || line.StartsWith("dissimilarity index ") ||
                line.StartsWith("rename from ") || line.StartsWith("rename to ") ||
                line.StartsWith("copy from ") || line.StartsWith("copy to "))
                continue;

            // Ellipsis ("...") marks a gap in context between sections.
            // Yield the current block if it has changes, then start fresh so that
            // the next section is matched independently without the prior context.
            if (line.Equals("..."))
            {
                if (currentBlock.HasChanges())
                {
                    yield return currentBlock;
                }
                currentBlock = new DiffBlock();
                isInChanges = false;
                startedAfterYield = false;
                oldLine = null;
                continue;
            }

            // Skip "No newline at end of file" marker
            // This appears as: \ No newline at end of file
            if (line.StartsWith("\\"))
                continue;

            // Start new block on hunk header
            if (line.StartsWith("@@"))
            {
                if (currentBlock.HasChanges())
                {
                    yield return currentBlock;
                }
                currentBlock = new DiffBlock();
                isInChanges = false;
                startedAfterYield = false;
                oldLine = TryParseHunkHeader(line, out var hunk) ? hunk.OldIndex : null;
                continue;
            }

            // Treat empty lines as context
            if (string.IsNullOrEmpty(line))
            {
                if (!isInChanges)
                {
                    currentBlock.BeforeContext.Add(line);
                }
                else
                {
                    if (HasMoreChanges(diffLines, isFileHeader, i + 1))
                    {
                        yield return currentBlock;
                        currentBlock = new DiffBlock();
                        currentBlock.BeforeContext.Add(line);
                        isInChanges = false;
                    }
                    else
                    {
                        currentBlock.AfterContext.Add(line);
                    }
                }
                oldLine++;
                continue;
            }

            // Check for invalid format
            if (!DiffLineHelper.IsValidDiffLine(line[0]))
                throw new InvalidDiffFormatException($"Invalid diff format: Line must start with space, '+' or '-': {line}");

            // Extract content after the prefix character (space/+/-)
            string content = DiffLineHelper.ExtractContent(line);

            // The first change fixes the block's start: its leading context is contiguous
            if (line[0] != ' ' && !isInChanges)
                currentBlock.ExpectedPosition = oldLine - currentBlock.BeforeContext.Count;

            if (line[0] != '+')
                oldLine++;

            switch (line[0])
            {
                case ' ':
                    if (!isInChanges)
                    {
                        if (startedAfterYield)
                        {
                            // Sliding window: replace BeforeContext to avoid accumulating
                            // non-adjacent context lines from separate hunks
                            currentBlock.BeforeContext.Clear();
                        }
                        currentBlock.BeforeContext.Add(content);
                    }
                    else
                    {
                        if (HasMoreChanges(diffLines, isFileHeader, i + 1))
                        {
                            yield return currentBlock;
                            currentBlock = new DiffBlock();
                            currentBlock.BeforeContext.Add(content);
                            isInChanges = false;
                            startedAfterYield = true;
                        }
                        else
                        {
                            currentBlock.AfterContext.Add(content);
                        }
                    }
                    break;

                case '-':
                    isInChanges = true;
                    startedAfterYield = false;
                    currentBlock.Removals.Add(content);
                    break;

                case '+':
                    isInChanges = true;
                    startedAfterYield = false;
                    currentBlock.Additions.Add(content);
                    break;
            }
        }

        if (currentBlock.HasChanges())
        {
            yield return currentBlock;
        }
    }

    private readonly record struct HunkRange(int OldIndex, int OldCount, int NewCount);

    private static bool TryParseHunkHeader(string line, out HunkRange range)
    {
        range = default;
        var match = HunkHeader.Match(line);
        if (!match.Success ||
            !int.TryParse(match.Groups[1].Value, out int oldStart) ||
            !TryParseCount(match.Groups[2], out int oldCount) ||
            !TryParseCount(match.Groups[4], out int newCount))
            return false;

        // With a zero count, the start is the line *before* the insertion point
        int oldIndex = oldCount == 0 ? oldStart : Math.Max(0, oldStart - 1);
        range = new HunkRange(oldIndex, oldCount, newCount);
        return true;
    }

    private static bool TryParseCount(Group group, out int count)
    {
        count = 1; // an omitted count means 1
        return !group.Success || int.TryParse(group.Value, out count);
    }

    /// <summary>
    /// Marks the "--- " / "+++ " lines that are file headers. Inside a hunk, as measured
    /// by the counts in its header, such lines are removals/additions. Without usable
    /// counts they are taken as file headers.
    /// </summary>
    private static bool[] FindFileHeaders(string[] lines)
    {
        var isFileHeader = new bool[lines.Length];
        int oldRemaining = 0, newRemaining = 0;

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];

            if (line.StartsWith("@@"))
            {
                bool parsed = TryParseHunkHeader(line, out var hunk);
                oldRemaining = parsed ? hunk.OldCount : 0;
                newRemaining = parsed ? hunk.NewCount : 0;
                continue;
            }

            if (line.StartsWith("diff ") || line.Equals("..."))
            {
                oldRemaining = newRemaining = 0;
                continue;
            }

            if (line.StartsWith("--- "))
            {
                // A complete file header while the hunk still expects more lines means the
                // counts are overstated. If they were right, this pair would end the hunk.
                bool overstated = (oldRemaining != 1 || newRemaining != 1) &&
                    i + 2 < lines.Length &&
                    lines[i + 1].StartsWith("+++ ") && lines[i + 2].StartsWith("@@");
                if (overstated)
                    oldRemaining = newRemaining = 0;
                isFileHeader[i] = oldRemaining <= 0;
            }
            else if (line.StartsWith("+++ "))
            {
                isFileHeader[i] = newRemaining <= 0;
            }

            if (isFileHeader[i])
                continue;

            char prefix = line.Length == 0 ? ' ' : line[0];
            if (prefix is ' ' or '-') oldRemaining--;
            if (prefix is ' ' or '+') newRemaining--;
        }

        return isFileHeader;
    }

    private static bool HasMoreChanges(string[] lines, bool[] isFileHeader, int startIndex)
    {
        for (int i = startIndex; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrEmpty(line)) continue;
            if (isFileHeader[i] || line.StartsWith("@@"))
                continue;
            // Skip "No newline at end of file" marker
            if (line.StartsWith("\\"))
                continue;

            if (line.Length > 0 && (line[0] == '-' || line[0] == '+'))
                return true;
        }
        return false;
    }
}