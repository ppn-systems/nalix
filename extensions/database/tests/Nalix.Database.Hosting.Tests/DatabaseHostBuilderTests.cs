// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Primitives;
using Nalix.Database.Hosting.Tests.TestSupport;
using Nalix.Database.Options;
using Nalix.Framework.Injection;
using Nalix.Hosting;
using NSubstitute;

namespace Nalix.Database.Hosting.Tests;

[Collection(TestCollections.DatabaseHost)]
public sealed class DatabaseHostBuilderTests
{
    [Fact]
    public void UseDirectory_WithRealTempDirectoryAndOptions_PersistsDataAcrossHostRestarts()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nalix_db_host_{Guid.NewGuid():N}");
        try
        {
            for (int run = 0; run < 2; run++)
            {
                Func<IListener>? capturedFactory = null;
                INetworkApplicationBuilder builder = Substitute.For<INetworkApplicationBuilder>();
                _ = builder.AddListener(Arg.Do<Func<IListener>>(f => capturedFactory = f));

                _ = builder.UseDatabase<HostedTestDbContext>(host =>
                {
                    _ = host
                        .UseDirectory(tempDir)
                        .UseTimeProvider(TimeProvider.System)
                        .EnableAutomaticSchemaUpgrade(true)
                        .ConfigureOptions(static opts =>
                        {
                            opts.SyncMode = WalSyncMode.FlushPerCommit;
                            opts.CheckpointOnDispose = true;
                        });
                });

                Assert.NotNull(capturedFactory);
                using IListener listener = capturedFactory!();
                try
                {
                    listener.Activate();

                    HostedTestDbContext ctx = InstanceManager.Instance.GetExistingInstance<HostedTestDbContext>()!;
                    if (run == 0)
                    {
                        _ = ctx.Items.Add(new HostedItem { Id = 77UL, Quantity = 9 });
                    }
                    else
                    {
                        Assert.True(ctx.Items.TryFind(77UL, out HostedItem loaded));
                        Assert.Equal(9, loaded.Quantity);
                    }
                }
                finally
                {
                    listener.Deactivate();
                }
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void UseEncryption_WithRealTempDirectory_EncryptsAndRecoversHostedDatabase()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nalix_db_host_enc_{Guid.NewGuid():N}");
        try
        {
            byte[] keyRaw = new byte[Bytes32.Size];
            Array.Fill(keyRaw, (byte)0x3D);
            Bytes32 masterKey = new(keyRaw);

            for (int run = 0; run < 2; run++)
            {
                Func<IListener>? capturedFactory = null;
                INetworkApplicationBuilder builder = Substitute.For<INetworkApplicationBuilder>();
                _ = builder.AddListener(Arg.Do<Func<IListener>>(f => capturedFactory = f));

                _ = builder.UseDatabase<HostedTestDbContext>(host =>
                {
                    _ = host
                        .UseDirectory(tempDir)
                        .UseEncryption(masterKey)
                        .ConfigureOptions(static opts =>
                        {
                            opts.SyncMode = WalSyncMode.FlushPerCommit;
                            opts.CheckpointOnDispose = true;
                        });
                });

                Assert.NotNull(capturedFactory);
                using IListener listener = capturedFactory!();
                try
                {
                    listener.Activate();

                    HostedTestDbContext ctx = InstanceManager.Instance.GetExistingInstance<HostedTestDbContext>()!;
                    Assert.True(ctx.IsEncrypted);

                    if (run == 0)
                    {
                        _ = ctx.Items.Add(new HostedItem { Id = 88UL, Quantity = 15 });
                    }
                    else
                    {
                        Assert.True(ctx.Items.TryFind(88UL, out HostedItem loaded));
                        Assert.Equal(15, loaded.Quantity);
                    }
                }
                finally
                {
                    listener.Deactivate();
                }
            }

            Assert.True(DatabaseEncryption.IsEncryptedDirectory(tempDir));
            Assert.True(DatabaseEncryption.VerifyKey(tempDir, masterKey));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
