// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using Nalix.Environment.IO;
using Xunit;

namespace Nalix.Environment.Tests.IO;

public sealed class DirectoriesHardeningTests : IDisposable
{
    private readonly string _testDir;

    public DirectoriesHardeningTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "NalixTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDir))
        {
            Directory.Delete(_testDir, true);
        }
    }

    [Fact]
    public void DeleteOldFiles_WhenOneTimestampIsRecent_KeepsFile()
    {
        string oldFilePath = Path.Combine(_testDir, "old.txt");
        File.WriteAllText(oldFilePath, "old content");

        // Set both to very old
        DateTime veryOld = DateTime.UtcNow.AddDays(-10);
        File.SetCreationTimeUtc(oldFilePath, veryOld);
        File.SetLastWriteTimeUtc(oldFilePath, veryOld);

        string partialOldFilePath = Path.Combine(_testDir, "partial.txt");
        File.WriteAllText(partialOldFilePath, "partial content");

        // Set only write time to old, creation is new
        File.SetLastWriteTimeUtc(partialOldFilePath, veryOld);
        File.SetCreationTimeUtc(partialOldFilePath, DateTime.UtcNow);

        // Run cleanup for files older than 1 day
        int deleted = Directories.DeleteOldFiles(_testDir, TimeSpan.FromDays(1));

        // Only the truly old file should be deleted
        Assert.Equal(1, deleted);
        Assert.False(File.Exists(oldFilePath));
        Assert.True(File.Exists(partialOldFilePath));
    }

    [Fact]
    public void CanAccessAllDirectories_WhenCalled_ReturnsBool()
    {
        bool result = Directories.CanAccessAllDirectories();
        Assert.IsType<bool>(result);
    }

    [Fact]
    public void TryWriteNewFile_WhenPrivate_RestrictsPermissionsToOwnerOnly()
    {
        string privatePath = Path.Combine(_testDir, "private.key");

        bool created = Directories.TryWriteNewFile(privatePath, "secret-key-material", isPrivate: true);
        Assert.True(created);
        Assert.False(Directories.TryWriteNewFile(privatePath, "overwrite", isPrivate: true));

        if (OperatingSystem.IsWindows())
        {
            FileSecurity security = FileSystemAclExtensions.GetAccessControl(new FileInfo(privatePath));
            Assert.True(security.AreAccessRulesProtected);

            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            SecurityIdentifier? currentUser = identity.User;
            SecurityIdentifier localSystem = new(WellKnownSidType.LocalSystemSid, null);
            SecurityIdentifier administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
            SecurityIdentifier users = new(WellKnownSidType.BuiltinUsersSid, null);
            SecurityIdentifier world = new(WellKnownSidType.WorldSid, null);
            SecurityIdentifier authenticatedUsers = new(WellKnownSidType.AuthenticatedUserSid, null);

            AuthorizationRuleCollection rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            Assert.True(rules.Count > 0);

            foreach (AuthorizationRule rule in rules)
            {
                FileSystemAccessRule fsRule = Assert.IsType<FileSystemAccessRule>(rule);
                Assert.NotEqual(users, fsRule.IdentityReference);
                Assert.NotEqual(world, fsRule.IdentityReference);
                Assert.NotEqual(authenticatedUsers, fsRule.IdentityReference);

                bool isAllowedSid =
                    (currentUser is not null && fsRule.IdentityReference.Equals(currentUser)) ||
                    fsRule.IdentityReference.Equals(localSystem) ||
                    fsRule.IdentityReference.Equals(administrators);
                Assert.True(isAllowedSid, $"Unexpected SID in private file ACL: {fsRule.IdentityReference}");
            }
        }
        else
        {
            UnixFileMode mode = File.GetUnixFileMode(privatePath);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }
    }

    [Theory]
    [InlineData("GameServer", "GameServer")]
    [InlineData("  ChatServer  ", "ChatServer")]
    public void ValidateAppName_WithSafeSegment_ReturnsTrimmedName(string input, string expected)
    {
        string actual = Directories.VALIDATE_APP_NAME(input);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("   ")]
    public void ValidateAppName_WithUnsafeSegment_ThrowsArgumentException(string input)
    {
        _ = Assert.Throws<ArgumentException>(() => Directories.VALIDATE_APP_NAME(input));
    }
}
