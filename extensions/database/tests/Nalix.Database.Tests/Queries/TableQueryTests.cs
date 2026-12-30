// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Queries;

public sealed class TableQueryTests
{
    [Fact]
    public void Where_WithFourChainedStatelessAndStatefulPredicates_FiltersAndMaterializesAccurately()
    {
        using GameDbContext db = GameDbContext.Create(static b => b.UseVolatileMemory());
        _ = db.SaveChanges(static scope =>
        {
            for (int i = 1; i <= 12; i++)
            {
                _ = scope.Players.Insert(new EfPlayer
                {
                    GuildId = 1U,
                    Level = i * 10,
                    Name = $"P_{i}"
                });
            }
        });

        db.Read(static scope =>
        {
            List<EfPlayer> list = scope.Players
                .AsQuery()
                .Where(static (in EfPlayer p) => p.Level >= 20)
                .Where(static (in EfPlayer p) => p.Level <= 110)
                .Where(static (in EfPlayer p) => (p.Level % 20) == 0)
                .Where(60, static (in EfPlayer p, int min) => p.Level >= min)
                .Where(static (in EfPlayer p, int min) => p.Level <= min + 40)
                .Skip(1)
                .Take(2)
                .ToList();

            Assert.Equal(2, list.Count);
            Assert.Equal(80, list[0].Level);
            Assert.Equal(100, list[1].Level);

            EfPlayer[] array = scope.Players
                .AsQuery()
                .Where(static (in EfPlayer p) => p.Level >= 100)
                .ToArray();
            Assert.Equal(3, array.Length);

            Span<EfPlayer> copyBuf = new EfPlayer[2];
            int copied = scope.Players
                .AsQuery()
                .Where(static (in EfPlayer p) => p.Level >= 100)
                .CopyTo(copyBuf);
            Assert.Equal(2, copied);

            Assert.True(scope.Players.AsQuery().Where(static (in EfPlayer p) => p.Level == 120).Any());
            Assert.True(scope.Players.AsQuery().Where(static (in EfPlayer p) => p.Level == 120).TryFirst(out EfPlayer first));
            Assert.Equal(120, first.Level);
            Assert.Equal(0UL, scope.Players.AsQuery().Where(static (in EfPlayer p) => p.Level == 9999).FirstOrDefault().Id);
        });
    }

    [Fact]
    public void TrySingle_WithZeroOneAndMultipleMatches_ReturnsTrueOnlyForExactSingleMatch()
    {
        using GameDbContext db = GameDbContext.Create(static b => b.UseVolatileMemory());
        _ = db.SaveChanges(static scope =>
        {
            _ = scope.Players.Insert(new EfPlayer { GuildId = 1U, Level = 10, Name = "A" });
            _ = scope.Players.Insert(new EfPlayer { GuildId = 1U, Level = 20, Name = "B" });
        });

        db.Read(static scope =>
        {
            Assert.False(scope.Players.AsQuery().Where(static (in EfPlayer p) => p.Level == 99).TrySingle(out _));
            Assert.True(scope.Players.AsQuery().Where(static (in EfPlayer p) => p.Level == 10).TrySingle(out EfPlayer one));
            Assert.Equal("A", one.Name);
            Assert.False(scope.Players.AsQuery().TrySingle(out _));
        });
    }

    [Fact]
    public void Skip_WhenCountIsNegative_ThrowsArgumentOutOfRangeException()
    {
        using GameDbContext db = GameDbContext.Create(static b => b.UseVolatileMemory());
        db.Read(static scope =>
        {
            _ = Assert.Throws<ArgumentOutOfRangeException>(() => _ = scope.Players.AsQuery().Skip(-1));
            _ = Assert.Throws<ArgumentOutOfRangeException>(() => _ = scope.Players.AsQuery().Take(-1));
        });
    }

    [Fact]
    public void WhereIndex_WithStatefulPredicatesAndRangeTerminals_ReturnsExpectedSlices()
    {
        using GameDbContext db = GameDbContext.Create(static b => b.UseVolatileMemory());
        _ = db.SaveChanges(static scope =>
        {
            _ = scope.Guilds.Insert(new EfGuild { Id = 2U, Tag = "TWO", Name = "Guild Two" });
            for (int i = 1; i <= 6; i++)
            {
                _ = scope.Players.Insert(new EfPlayer
                {
                    GuildId = i <= 4 ? 1U : 2U,
                    Level = i * 10,
                    Name = $"Idx_{i}"
                });
            }
        });

        db.Read(static scope =>
        {
            List<EfPlayer> idxSlice = scope.Players
                .WhereIndex(EfPlayer.IndexByGuildId, 1U)
                .Where(20, static (in EfPlayer p, int min) => p.Level >= min)
                .Skip(1)
                .Take(2)
                .ToList();
            Assert.Equal(2, idxSlice.Count);
            Assert.Equal(30, idxSlice[0].Level);
            Assert.Equal(40, idxSlice[1].Level);

            EfPlayer[] rangeSlice = scope.Players
                .WhereRange(EfPlayer.IndexByLevel, 10, 60)
                .Where(30, static (in EfPlayer p, int min) => p.Level >= min)
                .Where(static (in EfPlayer p, int _) => p.GuildId == 1U)
                .ToArray();
            Assert.Equal(2, rangeSlice.Length);
            Assert.True(scope.Players.WhereRange(EfPlayer.IndexByLevel, 50, 50).TrySingle(out EfPlayer p50));
            Assert.Equal("Idx_5", p50.Name);
        });
    }
}
