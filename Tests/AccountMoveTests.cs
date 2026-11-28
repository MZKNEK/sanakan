using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sanakan.Database;
using Sanakan.Database.Models;
using Sanakan.Database.Models.Analytics;
using Sanakan.Extensions;
using Sanakan.Services;
using Xunit;

namespace Artifacts
{
    public class AccountMoveTests : IDisposable
    {
        private readonly SqliteConnection _connection = new SqliteConnection("Data Source=:memory:");
        private readonly DateTime _now = new FixedTime().Now();
        private const ulong Old = 10, New = 20, Third = 30, BaseTag = 1;

        private sealed class TestDatabase : DatabaseContext
        {
            private readonly SqliteConnection _connection;
            public TestDatabase(SqliteConnection connection) : base(new FakeConfig()) => _connection = connection;
            protected override void OnConfiguring(DbContextOptionsBuilder builder) => builder.UseSqlite(_connection);
        }

        public AccountMoveTests()
        {
            _connection.Open();
            Sanakan.Database.SqliteText.RegisterPow(_connection);
            using var db = Open();
            db.Database.EnsureCreated();
            var bot = new User().Default(1, _now);
            bot.GameDeck.Tags.Add(new Tag { Id = BaseTag, Name = "ulubione" });
            db.Users.Add(bot);
            db.Users.Add(Player(Old, characterOffset: 0));
            db.WishlistCountData.Add(new WishlistCount { Id = 500, Count = 1, ACount = 1, Name = "A" });
            db.SaveChanges();
            AddExtras(db, Old);
        }

        private TestDatabase Open() => new TestDatabase(_connection);
        public void Dispose() => _connection.Dispose();

        private User Player(ulong id, ulong characterOffset)
        {
            var user = new User().Default(id, _now);
            user.TcCnt = (long)id * 100;
            user.Shinden = id + 1000;
            user.LeftAt = _now.AddDays(-3);
            user.Stats = new UserStats { DestroyedCards = (long)id };
            user.SMConfig.PsayMode = (long)id;
            user.TimeStatuses.Add(new TimeStatus { Type = StatusType.Daily, EndsAt = _now, IValue = (long)id });
            user.GameDeck.CTCnt = (long)id;
            user.GameDeck.ExpContainer = new ExpContainer { ExpCount = id, Level = ExpContainerLevel.Level1 };
            var ownTag = new Tag { Id = id * 10, Name = $"tag{id}", GameDeckId = id };
            user.GameDeck.Tags.Add(ownTag);
            user.GameDeck.Cards.Add(new Card { Id = id * 100, Character = 7 + characterOffset, Name = $"card{id}", FirstIdOwner = id, Tags = new List<Tag> { ownTag } });
            user.GameDeck.Cards.Add(new Card { Id = id * 100 + 1, Character = 8 + characterOffset, Name = $"card{id}b" });
            user.GameDeck.Items.Add(new Item { Type = ItemType.AffectionRecoverySmall, Name = "x", Count = (long)id });
            user.GameDeck.Figures.Add(new Figure { Name = $"figure{id}" });
            user.GameDeck.BoosterPacks.Add(new BoosterPack { Name = $"pack{id}", Characters = new List<ulong>() });
            user.GameDeck.PvPStats = new List<CardPvPStats> { new CardPvPStats { Type = FightType.NewVersus, Result = FightResult.Win } };
            user.GameDeck.Wishes.Add(new WishlistObject { Type = WishlistObjectType.Character, ObjectId = 500 + characterOffset, ObjectName = "A" });
            return user;
        }

        private void AddExtras(DatabaseContext db, ulong id)
        {
            // the base tag of the bot's deck is on a card too
            var card = db.Cards.Include(x => x.Tags).Single(x => x.Id == id * 100 + 1);
            card.Tags.Add(db.Tags.Single(x => x.Id == BaseTag));
            db.UserApiKeys.Add(new UserApiKey { UserId = id, Application = "app", KeyHash = $"hash{id}", CreatedAt = _now });
            db.UserProfiles.Add(new UserProfile { UserId = id, Layout = $"layout{id}", UpdatedAt = _now });
            db.ProfileUnlocks.Add(new ProfileUnlock { UserId = id, Feature = "frame", CreatedAt = _now });
            db.ProfilePictures.Add(new ProfilePicture { UserId = id, File = $"pic{id}.png", CreatedAt = _now });
            db.PvpDefeats.Add(new PvpDefeat { UserId = id, AttackerId = 99, Date = _now });
            db.PvpDefeats.Add(new PvpDefeat { UserId = 99, AttackerId = id, Date = _now });
            db.SaveChanges();
        }

        private void AddTarget()
        {
            using var db = Open();
            db.Users.Add(Player(New, characterOffset: 50));
            db.WishlistCountData.Add(new WishlistCount { Id = 550, Count = 1, ACount = 1, Name = "B" });
            db.SaveChanges();
            AddExtras(db, New);
        }

        private async Task<AccountMove.Result> MoveAsync(ulong from, ulong to, DateTime? at = null)
        {
            using var db = Open();
            return await AccountMove.MoveAsync(db, from, to, 5, at ?? _now);
        }

        private async Task<AccountMove.Result> UndoAsync(ulong id, DateTime? at = null)
        {
            using var db = Open();
            return await AccountMove.UndoAsync(db, id, at ?? _now);
        }

        // what the account with this id has now, described by the source data it came from
        private static async Task AssertHasDataOfAsync(DatabaseContext db, ulong id, ulong origin)
        {
            var user = await db.GetUserOrCreateAsync(id, new FixedTime());
            Assert.Equal((long)origin * 100, user.TcCnt);
            Assert.Equal(origin + 1000, user.Shinden);
            Assert.Equal((long)origin, user.Stats.DestroyedCards);
            Assert.Equal((long)origin, user.SMConfig.PsayMode);
            Assert.Equal((long)origin, user.TimeStatuses.Single().IValue);
            Assert.Equal(id, user.GameDeck.UserId);
            Assert.Equal((long)origin, user.GameDeck.CTCnt);
            Assert.Equal((double)origin, user.GameDeck.ExpContainer.ExpCount);
            Assert.Equal(new[] { origin * 100, origin * 100 + 1 }, user.GameDeck.Cards.Select(x => x.Id).OrderBy(x => x));
            Assert.Equal(new[] { origin * 10 }, user.GameDeck.Cards.Single(x => x.Id == origin * 100).Tags.Select(x => x.Id));
            Assert.Equal(new[] { BaseTag }, user.GameDeck.Cards.Single(x => x.Id == origin * 100 + 1).Tags.Select(x => x.Id));
            Assert.Equal(new[] { origin * 10 }, user.GameDeck.Tags.Select(x => x.Id));
            Assert.Equal((long)origin, user.GameDeck.Items.Single().Count);
            Assert.Equal($"figure{origin}", user.GameDeck.Figures.Single().Name);
            Assert.Equal(new[] { "Startowy pakiet", $"pack{origin}" }, user.GameDeck.BoosterPacks.Select(x => x.Name).OrderBy(x => x, StringComparer.Ordinal));
            Assert.Single(user.GameDeck.PvPStats);
            Assert.Single(user.GameDeck.Wishes);
            Assert.Equal($"hash{origin}", (await db.UserApiKeys.SingleAsync(x => x.UserId == id)).KeyHash);
            Assert.Equal($"layout{origin}", (await db.UserProfiles.SingleAsync(x => x.UserId == id)).Layout);
            Assert.True(await db.ProfileUnlocks.AnyAsync(x => x.UserId == id && x.Feature == "frame"));
            Assert.Equal($"pic{origin}.png", (await db.ProfilePictures.SingleAsync(x => x.UserId == id)).File);
            Assert.Equal(1, await db.PvpDefeats.CountAsync(x => x.UserId == id));
            Assert.Equal(1, await db.PvpDefeats.CountAsync(x => x.AttackerId == id));
        }

        [Fact]
        public async Task Move_ToAnEmptyId_TakesEverythingAndRemovesTheOldId()
        {
            var result = await MoveAsync(Old, New);

            Assert.Null(result.Error);
            Assert.Equal(2, result.MovedCards);
            Assert.Null(result.Transfer.Backup);

            using var db = Open();
            await AssertHasDataOfAsync(db, New, Old);
            Assert.Null((await db.Users.SingleAsync(x => x.Id == New)).LeftAt);
            Assert.False(await db.Users.AnyAsync(x => x.Id == Old));
            Assert.False(await db.GameDecks.AnyAsync(x => x.Id == Old));
            Assert.False(await db.Cards.AnyAsync(x => x.GameDeckId == Old));
            Assert.False(await db.UserProfiles.AnyAsync(x => x.UserId == Old));
            Assert.False(await db.PvpDefeats.AnyAsync(x => x.UserId == Old || x.AttackerId == Old));
            // history keeps the old id
            Assert.Equal(Old, (await db.Cards.SingleAsync(x => x.Id == Old * 100)).FirstIdOwner);
            Assert.Equal(1, (await db.WishlistCountData.SingleAsync(x => x.Id == 500)).Count);
        }

        [Fact]
        public async Task Move_OverAnExistingAccount_ReplacesItAndTheUndoBringsBothBack()
        {
            AddTarget();

            var moved = await MoveAsync(Old, New);
            Assert.Null(moved.Error);
            Assert.Equal(2, moved.ReplacedCards);
            Assert.NotNull(moved.Transfer.Backup);

            using (var db = Open())
            {
                await AssertHasDataOfAsync(db, New, Old);
                Assert.False(await db.Users.AnyAsync(x => x.Id == Old));
                Assert.False(await db.Cards.AnyAsync(x => x.Id == New * 100 || x.Id == New * 100 + 1));
                Assert.False(await db.Tags.AnyAsync(x => x.Id == New * 10));
                Assert.Equal(0, (await db.WishlistCountData.SingleAsync(x => x.Id == 550)).Count);
                Assert.Equal(1, (await db.WishlistCountData.SingleAsync(x => x.Id == 500)).Count);
                Assert.True(await db.Tags.AnyAsync(x => x.Id == BaseTag));
            }

            var undone = await UndoAsync(moved.Transfer.Id);
            Assert.Null(undone.Error);
            Assert.Equal(0, undone.ReplacedCards);

            using (var db = Open())
            {
                await AssertHasDataOfAsync(db, Old, Old);
                await AssertHasDataOfAsync(db, New, New);
                Assert.Equal(1, (await db.WishlistCountData.SingleAsync(x => x.Id == 550)).Count);
                Assert.Equal(1, (await db.WishlistCountData.SingleAsync(x => x.Id == 500)).Count);
                var transfer = await db.AccountTransfers.SingleAsync();
                Assert.Equal(_now, transfer.RevertedAt);
                Assert.Null(transfer.Backup);
            }

            Assert.NotNull((await UndoAsync(moved.Transfer.Id)).Error);
        }

        [Fact]
        public async Task Undo_ReplacesAFreshAccountMadeUnderTheOldId()
        {
            var moved = await MoveAsync(Old, New);
            using (var db = Open())
            {
                var fresh = new User().Default(Old, _now);
                fresh.GameDeck.Cards.Add(new Card { Id = 9999, Character = 1, Name = "fresh" });
                db.Users.Add(fresh);
                await db.SaveChangesAsync();
            }

            var undone = await UndoAsync(moved.Transfer.Id);

            Assert.Null(undone.Error);
            Assert.Equal(1, undone.ReplacedCards);
            using var read = Open();
            await AssertHasDataOfAsync(read, Old, Old);
            Assert.False(await read.Cards.AnyAsync(x => x.Id == 9999));
            Assert.False(await read.Users.AnyAsync(x => x.Id == New));
        }

        [Fact]
        public async Task Undo_IsPossibleOnlyWithinTheUndoPeriod()
        {
            AddTarget();
            var moved = await MoveAsync(Old, New);

            using (var db = Open())
            {
                Assert.Equal(0, await AccountMove.ForgetExpiredBackupsAsync(db, _now + AccountMove.UndoPeriod));
                Assert.Equal(1, await AccountMove.ForgetExpiredBackupsAsync(db, _now + AccountMove.UndoPeriod + TimeSpan.FromMinutes(1)));
            }

            using (var db = Open())
                Assert.Null((await db.AccountTransfers.SingleAsync()).Backup);

            var late = await UndoAsync(moved.Transfer.Id, _now + AccountMove.UndoPeriod + TimeSpan.FromMinutes(1));
            Assert.NotNull(late.Error);

            using var read = Open();
            await AssertHasDataOfAsync(read, New, Old);
        }

        [Fact]
        public async Task Undo_WaitsForALaterMoveOfTheSameAccounts()
        {
            var first = await MoveAsync(Old, New);
            var second = await MoveAsync(New, Third);

            Assert.NotNull((await UndoAsync(first.Transfer.Id)).Error);
            Assert.Null((await UndoAsync(second.Transfer.Id)).Error);
            Assert.Null((await UndoAsync(first.Transfer.Id)).Error);

            using var read = Open();
            await AssertHasDataOfAsync(read, Old, Old);
            Assert.False(await read.Users.AnyAsync(x => x.Id == New || x.Id == Third));
        }

        [Theory]
        [InlineData(Old, Old)]
        [InlineData(Old, 1)]
        [InlineData(1, New)]
        [InlineData(77, New)]
        public async Task Move_RefusesWrongAccounts(ulong from, ulong to)
        {
            var result = await MoveAsync(from, to);

            Assert.NotNull(result.Error);
            using var read = Open();
            Assert.Empty(await read.AccountTransfers.ToListAsync());
            await AssertHasDataOfAsync(read, Old, Old);
        }

        [Fact]
        public void Backup_CoversEveryTableThatPointsAtAUserOrADeck()
        {
            using var db = Open();
            var principals = new[] { typeof(User), typeof(GameDeck) };
            var dependents = db.Model.GetEntityTypes().SelectMany(x => x.GetForeignKeys())
                .Where(x => principals.Contains(x.PrincipalEntityType.ClrType))
                .Select(x => x.DeclaringEntityType.ClrType).Distinct().OrderBy(x => x.Name).ToList();

            Assert.Equal(AccountMove.BackedUpDependents.OrderBy(x => x.Name), dependents);
        }
    }
}
