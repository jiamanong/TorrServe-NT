using System;
using System.Collections.Generic;

namespace TorrServe.Windows.Services;

/// <summary>
/// Pure ownership checks for Windows shell/startup integration entries.
/// A command is owned only when its executable token resolves to the expected
/// TorrServe NT executable; foreign, legacy and malformed values are preserved.
/// </summary>
internal static class IntegrationOwnership
{
    public const string ShellOpenArgumentPlaceholder = "%1";

    public static string FormatRunCommand(string executablePath)
    {
        var fullPath = NormalizeExecutablePath(executablePath)
            ?? throw new ArgumentException("A valid executable path is required.", nameof(executablePath));
        return "\"" + fullPath + "\"";
    }

    public static string FormatShellOpenCommand(string executablePath)
    {
        var fullPath = NormalizeExecutablePath(executablePath)
            ?? throw new ArgumentException("A valid executable path is required.", nameof(executablePath));
        return "\"" + fullPath + "\" \"" + ShellOpenArgumentPlaceholder + "\"";
    }

    public static bool IsOwnedCommand(string? commandLine, string? expectedExecutablePath)
    {
        var expected = NormalizeExecutablePath(expectedExecutablePath);
        if (expected is null || string.IsNullOrWhiteSpace(commandLine)) return false;

        var expanded = Environment.ExpandEnvironmentVariables(commandLine);
        var args = SplitCommandLine(expanded);
        if (args.Count == 0) return false;

        var actual = NormalizeExecutablePath(args[0]);
        return actual is not null
            && string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }

    public static string? TryParseExecutablePath(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return null;
        var expanded = Environment.ExpandEnvironmentVariables(commandLine);
        var args = SplitCommandLine(expanded);
        return args.Count == 0 ? null : NormalizeExecutablePath(args[0]);
    }

    /// <summary>
    /// Splits a Windows command line using CommandLineToArgvW quoting rules:
    /// whitespace outside quotes separates arguments, doubled quotes inside a
    /// quoted argument emit a literal quote, and backslashes are literal except
    /// before a quote.
    /// </summary>
    public static IReadOnlyList<string> SplitCommandLine(string? commandLine)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(commandLine)) return result;

        var index = 0;
        while (index < commandLine.Length)
        {
            while (index < commandLine.Length && char.IsWhiteSpace(commandLine[index])) index++;
            if (index >= commandLine.Length) break;

            var argument = new System.Text.StringBuilder();
            var inQuotes = false;
            while (index < commandLine.Length)
            {
                var current = commandLine[index];
                if (!inQuotes && char.IsWhiteSpace(current)) break;

                if (current == '\\')
                {
                    var slashStart = index;
                    while (index < commandLine.Length && commandLine[index] == '\\') index++;
                    var slashCount = index - slashStart;
                    if (index < commandLine.Length && commandLine[index] == '"')
                    {
                        argument.Append('\\', slashCount / 2);
                        if (slashCount % 2 == 0)
                        {
                            inQuotes = !inQuotes;
                        }
                        else
                        {
                            argument.Append('"');
                        }
                        index++;
                    }
                    else
                    {
                        argument.Append('\\', slashCount);
                    }
                    continue;
                }

                if (current == '"')
                {
                    if (inQuotes && index + 1 < commandLine.Length && commandLine[index + 1] == '"')
                    {
                        argument.Append('"');
                        index += 2;
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                        index++;
                    }
                    continue;
                }

                argument.Append(current);
                index++;
            }

            // An unterminated quoted argument is malformed; callers must not
            // infer ownership from a partially parsed command.
            if (inQuotes) return Array.Empty<string>();
            result.Add(argument.ToString());
        }
        return result;
    }

    private static string? NormalizeExecutablePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim();
        if (trimmed.Contains('"') || trimmed.Contains('\0')) return null;
        if (!Path.IsPathFullyQualified(trimmed)) return null;
        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
        catch (PathTooLongException)
        {
            return null;
        }
    }
}
