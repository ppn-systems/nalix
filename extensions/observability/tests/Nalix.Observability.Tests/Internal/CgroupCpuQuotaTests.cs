// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Observability.Internal;

namespace Nalix.Observability.Tests.Internal;

/// <summary>
/// Verifies <see cref="CgroupCpuQuota"/> on control group trees built by the test.
/// </summary>
public sealed class CgroupCpuQuotaTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cg-" + Path.GetRandomFileName());

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData("50000 100000", "max 100000", 0.5)]
    [InlineData("max 100000", "150000 100000", 1.5)]
    [InlineData("300000 100000", "200000 100000", 2.0)]
    [InlineData("100000 100000", "200000 100000", 1.0)]
    [InlineData("max 100000", "max 100000", null)]
    [InlineData(null, null, null)]
    [InlineData("garbage", "100000 zero", null)]
    [InlineData("", "0 0", null)]
    public void Read_WithVersion2_ReturnsTheSmallestQuotaOfGroupAndParents(string? group, string? parent, double? expected)
    {
        this.Mount("cgroup2", "rw", "/", "unified");
        this.Group("0::/a/b");
        this.Put("unified/a/b/cpu.max", group);
        this.Put("unified/a/cpu.max", parent);

        Assert.Equal(expected, CgroupCpuQuota.Read(_root));
    }

    [Theory]
    [InlineData("50000", "-1", "cpu", 0.5)]
    [InlineData("-1", "150000", "cpu", 1.5)]
    [InlineData("300000", "200000", "cpu,cpuacct", 2.0)]
    [InlineData("-1", "-1", "cpu,cpuacct", null)]
    [InlineData(null, null, "cpu", null)]
    [InlineData("junk", "-7", "cpu", null)]
    public void Read_WithVersion1_ReturnsTheSmallestQuotaOfGroupAndParents(string? group, string? parent, string controllers, double? expected)
    {
        this.Mount("cgroup", "rw," + controllers, "/", controllers);
        this.Group($"5:memory:/other\n4:{controllers}:/a/b");
        foreach ((string directory, string? quota) in new[] { ("a/b", group), ("a", parent) })
        {
            this.Put($"{controllers}/{directory}/cpu.cfs_quota_us", quota);
            this.Put($"{controllers}/{directory}/cpu.cfs_period_us", quota is null ? null : "100000");
        }

        Assert.Equal(expected, CgroupCpuQuota.Read(_root));
    }

    [Fact]
    public void Read_WhenThePathDoesNotExistInTheContainer_TakesTheQuotaOfTheMountPoint()
    {
        this.Mount("cgroup2", "rw", "/", "unified");
        this.Group("0::/docker/0123456789");
        this.Put("unified/cpu.max", "25000 100000");

        Assert.Equal(0.25, CgroupCpuQuota.Read(_root));
    }

    [Fact]
    public void Read_WhenTheMountShowsASubtree_DoesNotRepeatItsPath()
    {
        this.Mount("cgroup", "rw,cpu", "/docker/abc", "cpu");
        this.Group("4:cpu:/docker/abc/worker");
        this.Put("cpu/worker/cpu.cfs_quota_us", "75000");
        this.Put("cpu/worker/cpu.cfs_period_us", "100000");

        Assert.Equal(0.75, CgroupCpuQuota.Read(_root));
    }

    [Fact]
    public void Read_WhenTheGroupIsOutsideTheNamespace_ReadsOnlyTheMountPoint()
    {
        this.Mount("cgroup2", "rw", "/", "unified");
        this.Group("0::/../escaped");
        this.Put("escaped/cpu.max", "10000 100000");
        this.Put("unified/cpu.max", "200000 100000");

        Assert.Equal(2.0, CgroupCpuQuota.Read(_root));
    }

    [Fact]
    public void Read_WhenTheGroupNameContainsTwoDots_KeepsItsQuota()
    {
        this.Mount("cgroup2", "rw", "/", "unified");
        this.Group("0::/a..b");
        this.Put("unified/a..b/cpu.max", "50000 100000");

        Assert.Equal(0.5, CgroupCpuQuota.Read(_root));
    }

    [Fact]
    public void Read_WhenAnotherSubtreeIsAlsoMounted_IgnoresItsQuota()
    {
        this.Put("mountinfo", this.MountLine("cgroup2", "rw", "/", "unified") + "\n" + this.MountLine("cgroup2", "rw", "/docker/other", "other"));
        this.Group("0::/me");
        this.Put("unified/me/cpu.max", "max 100000");
        this.Put("other/cpu.max", "10000 100000");

        Assert.Null(CgroupCpuQuota.Read(_root));
    }

    [Fact]
    public void Read_WhenTheOnlyMountShowsAnotherSubtree_TakesTheQuotaOfItsMountPoint()
    {
        this.Mount("cgroup2", "rw", "/docker/other", "unified");
        this.Group("0::/me");
        this.Put("unified/cpu.max", "10000 100000");

        Assert.Equal(0.1, CgroupCpuQuota.Read(_root));
    }

    [Fact]
    public void Read_WithoutTheProcFiles_ReturnsNull() => Assert.Null(CgroupCpuQuota.Read(_root));

    private void Mount(string type, string superOptions, string root, string directory)
    {
        string other = "22 1 0:21 / /proc rw - proc proc rw";
        this.Put("mountinfo", other + "\n" + this.MountLine(type, superOptions, root, directory));
    }

    private string MountLine(string type, string superOptions, string root, string directory)
    {
        string mountPoint = Path.Combine(_root, directory).Replace(" ", "\\040", StringComparison.Ordinal);
        return $"30 25 0:26 {root} {mountPoint} rw,nosuid shared:4 - {type} {type} {superOptions}";
    }

    private void Group(string lines) => this.Put("cgroup", lines);

    private void Put(string relative, string? content)
    {
        if (content is null)
        {
            return;
        }

        string path = Path.Combine(_root, relative);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content + "\n");
    }
}
