using System.Security.Cryptography;
using System.Text;
using Galley.Core.Events;

namespace Galley.Core.Skills;

/// <summary>
/// A skill: a folder with a SKILL.md (front matter with a description, then the procedure) and the files it needs,
/// the format Claude Code and others use. <see cref="Problem"/> says why it cannot be given to an agent.
/// </summary>
public sealed record Skill(string Name, string Description, string Folder, string? Problem = null)
{
    public bool IsUsable => Problem is null;
}

/// <summary>
/// The owner's skills, shared by all projects: one folder each in <c>skills</c> in Galley's home. An agent profile
/// names the ones its runs get. Read again every time, so what the owner changes there counts for the next run.
/// </summary>
public static class SkillLibrary
{
    public const string FileName = "SKILL.md";

    /// <summary>A skill is copied into every worktree that gets it; something this big is a mistake.</summary>
    public const int MaxFiles = 200;
    public const long MaxBytes = 2 * 1024 * 1024;

    public static string FolderFor(string galleyHome) => Path.Combine(galleyHome, "skills");

    /// <summary>All skills by name, also those with a problem (the owner should see why one is not used).</summary>
    public static IReadOnlyList<Skill> Load(string galleyHome)
    {
        var root = FolderFor(galleyHome);
        try
        {
            return Directory.Exists(root)
                ? [.. Directory.GetDirectories(root).Where(d => !Path.GetFileName(d).StartsWith('.')).Select(Read).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)]
                : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The usable skills among <paramref name="names"/>, and the names there is no usable skill for.</summary>
    public static (IReadOnlyList<Skill> Found, IReadOnlyList<string> Missing) Pick(IReadOnlyList<Skill> skills, IReadOnlyList<string> names)
    {
        var found = new List<Skill>();
        var missing = new List<string>();
        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (skills.FirstOrDefault(s => s.IsUsable && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) is { } skill)
            {
                found.Add(skill);
            }
            else
            {
                missing.Add(name);
            }
        }

        return (found, missing);
    }

    private static Skill Read(string folder)
    {
        var name = Path.GetFileName(folder);
        try
        {
            var file = Path.Combine(folder, FileName);
            if (!name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            {
                return new Skill(name, "", folder, "the folder's name may have only letters (a-z), digits, '-', '_' and '.'");
            }

            if (!File.Exists(file))
            {
                return new Skill(name, "", folder, $"no {FileName} in its folder");
            }

            var description = Description(File.ReadAllText(file));
            var files = Files(folder);
            var problem = description.Length == 0 ? $"its {FileName} has no description, so an agent cannot tell what it is for"
                : files is null ? "it contains a link to somewhere else"
                : files.Count > MaxFiles || files.Sum(f => new FileInfo(f).Length) > MaxBytes ? $"too big (at most {MaxFiles} files and {MaxBytes / 1024 / 1024} MB)"
                : null;
            return new Skill(name, description, folder, problem);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new Skill(name, "", folder, $"it cannot be read: {e.Message}");
        }
    }

    /// <summary>The description in the front matter, on one line; also one written over several lines (YAML &gt; or |).</summary>
    public static string Description(string markdown)
    {
        var lines = markdown.TrimStart('﻿').Replace("\r\n", "\n").Split('\n');
        var end = lines[0].Trim() == "---" ? Array.FindIndex(lines, 1, l => l.Trim() == "---") : -1;
        var start = end < 0 ? -1 : Array.FindIndex(lines, 1, end - 1, l => l.StartsWith("description:", StringComparison.Ordinal));
        if (start < 0)
        {
            return "";
        }

        var first = lines[start]["description:".Length..].Trim();
        var rest = lines[(start + 1)..end].TakeWhile(l => l.Length == 0 || char.IsWhiteSpace(l[0])).Select(l => l.Trim());
        var text = string.Join(' ', new[] { first is ">" or "|" or ">-" or "|-" or ">+" or "|+" ? "" : first }.Concat(rest).Where(l => l.Length > 0));
        return text.Length >= 2 && (text[0] is '"' or '\'') && text[^1] == text[0] ? text[1..^1].Trim() : text;
    }

    /// <summary>Its files (without a .git folder), or null when something in it is a link: what it points at would be copied unseen.</summary>
    internal static List<string>? Files(string folder)
    {
        var files = new List<string>();
        return Collect(new DirectoryInfo(folder)) ? files : null;

        bool Collect(DirectoryInfo directory)
        {
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }

            foreach (var entry in directory.EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                if (entry.Name == ".git")
                {
                    continue;
                }

                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || entry is DirectoryInfo inner && !Collect(inner))
                {
                    return false;
                }

                if (entry is FileInfo)
                {
                    files.Add(entry.FullName);
                    if (files.Count > MaxFiles)
                    {
                        return true; // too big either way
                    }
                }
            }

            return true;
        }
    }

    /// <summary>A short hash of all its files: runs with the same version of a skill can be compared.</summary>
    internal static string VersionOf(string folder)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in Files(folder) ?? [])
        {
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(folder, file).Replace('\\', '/') + "\n"));
            hash.AppendData(SHA256.HashData(File.ReadAllBytes(file)));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset())[..12];
    }
}

/// <summary>
/// The skills of a run, as copies in its worktree while the agent works: inside the only place an agent may read, so
/// it works the same for every agent. The folder ignores itself for git and is gone before the commit, the check
/// and the review, so it never becomes part of the work.
/// </summary>
public static class RunSkills
{
    public const string Folder = ".galley-skills";

    private const string Marker = "# put here by Galley for the length of a run; never committed\n*\n";

    /// <summary>Copies the skills in and returns what the agent got, each with its version.</summary>
    public static IReadOnlyList<SkillGiven> Put(string worktree, IReadOnlyList<Skill> skills)
    {
        var root = Path.Combine(worktree, Folder);
        if (Directory.Exists(root))
        {
            // Left by a run that was killed; anything else by that name is the project's and is not ours to replace.
            var ignore = Path.Combine(root, ".gitignore");
            if (!File.Exists(ignore) || File.ReadAllText(ignore).Replace("\r\n", "\n") != Marker)
            {
                return skills.Count == 0 ? [] : throw new IOException($"the project has a folder {Folder} of its own, where Galley would put the profile's skills");
            }

            Remove(worktree);
        }

        if (skills.Count == 0)
        {
            return [];
        }

        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, ".gitignore"), Marker);
        try
        {
            return Copy(root, skills);
        }
        catch
        {
            Remove(worktree);
            throw;
        }
    }

    private static List<SkillGiven> Copy(string root, IReadOnlyList<Skill> skills)
    {
        var given = new List<SkillGiven>();
        foreach (var skill in skills)
        {
            var target = Path.Combine(root, skill.Name);
            foreach (var file in SkillLibrary.Files(skill.Folder) ?? throw new IOException($"the skill {skill.Name} contains a link to somewhere else"))
            {
                var copy = Path.Combine(target, Path.GetRelativePath(skill.Folder, file));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy);
                File.SetAttributes(copy, FileAttributes.Normal); // a read-only copy could not be removed
            }

            given.Add(new SkillGiven(skill.Name, SkillLibrary.VersionOf(target)));
        }

        return given;
    }

    public static void Remove(string worktree)
    {
        var root = Path.Combine(worktree, Folder);
        for (var attempt = 1; Directory.Exists(root); attempt++)
        {
            try
            {
                Directory.Delete(root, recursive: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 10)
            {
                Thread.Sleep(100); // a process the agent started may still have a file open
            }
        }
    }

    /// <summary>Where the agent finds a skill, from the worktree's root.</summary>
    public static string PathOf(string name) => $"{Folder}/{name}/{SkillLibrary.FileName}";

    public static void AppendTo(StringBuilder prompt, IReadOnlyList<Skill> skills)
    {
        if (skills.Count == 0)
        {
            return;
        }

        prompt.AppendLine()
            .AppendLine("Skills the owner gave you: procedures, each in a file in this worktree. Before you start, open the file of every")
            .AppendLine("skill that fits this ticket and follow it; leave the others (where one differs from the project's instructions, the project's hold).");
        foreach (var skill in skills)
        {
            prompt.AppendLine($"- {PathOf(skill.Name)}: {skill.Description}");
        }

        prompt.AppendLine($"{Folder}/ is not part of the project and is removed when you finish: change nothing in it and do not refer to it in your work.");
    }

    /// <summary>Whether a tool call opened the skill's file, whichever tool it was.</summary>
    public static bool Opens(string toolInputJson, string name) =>
        toolInputJson.Replace("\\\\", "/").Replace('\\', '/').Contains(PathOf(name), StringComparison.OrdinalIgnoreCase);
}
