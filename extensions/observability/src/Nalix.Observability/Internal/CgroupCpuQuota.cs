// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;

namespace Nalix.Observability.Internal;

/// <summary>
/// Reads the CPU quota of the control groups (cgroup, version 1 and 2) this process is in.
/// </summary>
internal static class CgroupCpuQuota
{
    /// <summary>
    /// Returns the smallest quota, in cores, of the process's control group and all its parents, or
    /// <see langword="null"/> when there is none or it cannot be read.
    /// </summary>
    /// <param name="procDirectory">The directory holding the <c>cgroup</c> and <c>mountinfo</c> files of the process.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:Do not catch general exception types",
        Justification = "A quota that cannot be read is no quota; the report must not fail for it.")]
    public static double? Read(string procDirectory)
    {
        try
        {
            string[] mounts = File.ReadAllLines(Path.Combine(procDirectory, "mountinfo"));
            double? smallest = null;

            // "<id>:<controllers>:<path>"; version 2 is the line without controllers.
            foreach (string line in File.ReadLines(Path.Combine(procDirectory, "cgroup")))
            {
                string[] parts = line.Split(':', 3);
                if (parts.Length != 3)
                {
                    continue;
                }

                bool unified = parts[1].Length == 0;
                if (!unified && !HAS_CPU(parts[1]))
                {
                    continue;
                }

                foreach ((string root, string mountPoint) in MOUNTS_FOR(parts[2], mounts, unified))
                {
                    smallest = SMALLER(smallest, WALK(mountPoint, BELOW(parts[2], root), unified));
                }
            }

            return smallest;
        }
        catch
        {
            return null;
        }
    }

    // Which mounts to read for a group: those that show it. A mount of another subtree holds the quota of other
    // processes. When none shows the group (a container may name it differently), all are read, at their mount points.
    private static List<(string Root, string MountPoint)> MOUNTS_FOR(string group, string[] lines, bool unified)
    {
        List<(string Root, string MountPoint)> all = [];
        foreach (string line in lines)
        {
            if (TRY_PARSE_MOUNT(line, unified, out string root, out string mountPoint))
            {
                all.Add((root, mountPoint));
            }
        }

        List<(string Root, string MountPoint)> showing = all.FindAll(mount => SHOWS(mount.Root, group));
        return showing.Count > 0 ? showing : all;
    }

    private static bool SHOWS(string root, string group)
        => root == "/" || group == root || group.StartsWith(root + "/", StringComparison.Ordinal);

    private static bool HAS_CPU(string list) => Array.IndexOf(list.Split(','), "cpu") >= 0;

    // "36 35 98:0 <root> <mount point> <options> [<tags>] - <type> <source> <super options>"
    private static bool TRY_PARSE_MOUNT(string line, bool unified, out string root, out string mountPoint)
    {
        root = mountPoint = string.Empty;

        // Most mounts are something else; do not split those.
        if (!line.Contains(" - cgroup", StringComparison.Ordinal))
        {
            return false;
        }

        string[] fields = line.Split(' ');
        int separator = Array.IndexOf(fields, "-");
        if (separator < 5 || fields.Length < separator + 4)
        {
            return false;
        }

        bool matches = unified
            ? fields[separator + 1] == "cgroup2"
            : fields[separator + 1] == "cgroup" && HAS_CPU(fields[separator + 3]);
        if (!matches)
        {
            return false;
        }

        root = UNESCAPE(fields[3]);
        mountPoint = UNESCAPE(fields[4]);
        return true;
    }

    // mountinfo writes blank, tab, line feed and backslash as octal escapes.
    private static string UNESCAPE(string value)
        => value.Replace("\\040", " ", StringComparison.Ordinal)
                .Replace("\\011", "\t", StringComparison.Ordinal)
                .Replace("\\012", "\n", StringComparison.Ordinal)
                .Replace("\\134", "\\", StringComparison.Ordinal);

    // The path of the group below the mount point. A mount may show only a subtree, whose path is then not repeated.
    private static string BELOW(string group, string root)
    {
        if (root != "/" && SHOWS(root, group))
        {
            group = group[root.Length..];
        }

        // A group outside the process's cgroup namespace reads as "/..": only the mount point is certain then.
        return Array.IndexOf(group.Split('/'), "..") >= 0 ? string.Empty : group.Trim('/');
    }

    // From the group up to and including the mount point; a directory that does not exist holds no quota.
    private static double? WALK(string mountPoint, string below, bool unified)
    {
        double? smallest = null;
        while (true)
        {
            string directory = below.Length == 0 ? mountPoint : Path.Combine(mountPoint, below);
            smallest = SMALLER(smallest, unified ? READ_V2(directory) : READ_V1(directory));
            if (below.Length == 0)
            {
                return smallest;
            }

            below = below[..Math.Max(0, below.AsSpan().LastIndexOf('/'))];
        }
    }

    // "<quota|max> <period>"
    private static double? READ_V2(string directory)
    {
        string[] values = FIRST_LINE(Path.Combine(directory, "cpu.max")).Split(' ');
        return values.Length == 2 ? CORES(values[0], values[1]) : null;
    }

    // A quota of -1 means none.
    private static double? READ_V1(string directory)
        => CORES(FIRST_LINE(Path.Combine(directory, "cpu.cfs_quota_us")), FIRST_LINE(Path.Combine(directory, "cpu.cfs_period_us")));

    private static string FIRST_LINE(string path)
        => File.Exists(path) ? File.ReadLines(path).FirstOrDefault()?.Trim() ?? string.Empty : string.Empty;

    private static double? CORES(string quota, string period)
        => long.TryParse(quota, NumberStyles.None, CultureInfo.InvariantCulture, out long q) && q > 0 &&
           long.TryParse(period, NumberStyles.None, CultureInfo.InvariantCulture, out long p) && p > 0
            ? (double)q / p
            : null;

    private static double? SMALLER(double? a, double? b) => a is null || b < a ? b ?? a : a;
}
