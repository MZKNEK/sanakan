using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Newtonsoft.Json;
using Sanakan.Database;
using Sanakan.Database.Models;
using Sanakan.Extensions;

namespace Sanakan.Services
{
    // Moves a whole game account to another Discord id: what the target had is replaced and the source id is gone.
    // The replaced data is kept in the transfer record, so the move can be undone within UndoPeriod. History
    // (exchanges, gifts, lottery, activity, telemetry, moderation) stays under the old id.
    public static class AccountMove
    {
        public static readonly TimeSpan UndoPeriod = TimeSpan.FromDays(30);
        public const ulong BotAccount = 1;

        public enum Failure
        {
            None,
            SameAccount,
            ProtectedAccount,
            MissingSource,
            UnknownTransfer,
            AlreadyUndone,
            UndoExpired,
            LaterTransfer,
            MissingTarget,
        }

        public record Result(Failure Failure, string Error, AccountTransfer Transfer = null, int MovedCards = 0, int ReplacedCards = 0);

        public record Summary(ulong Id, ulong FromId, ulong ToId, ulong DevId, DateTime Date, DateTime? RevertedAt, bool KeptTargetData)
        {
            public DateTime UndoUntil => Date + UndoPeriod;
            public bool CanUndo(DateTime now) => RevertedAt == null && UndoUntil >= now;
        }

        private static Result Fail(Failure failure, string error) => new Result(failure, error);

        public sealed class Backup
        {
            public User User { get; set; }
            public List<UserApiKey> ApiKeys { get; set; } = new();
            public List<UserProfile> Profiles { get; set; } = new();
            public List<ProfileUnlock> Unlocks { get; set; } = new();
            public List<ProfilePicture> Pictures { get; set; } = new();
            public List<PvpDefeat> Defeats { get; set; } = new();
            public List<LazyPlayer> Lazy { get; set; } = new();
        }

        // the tables whose rows point at a user or a deck by a foreign key, all of them go into a backup
        public static readonly Type[] BackedUpDependents =
        {
            typeof(UserStats), typeof(SlotMachineConfig), typeof(TimeStatus), typeof(GameDeck), typeof(UserApiKey),
            typeof(UserProfile), typeof(ProfileUnlock), typeof(ProfilePicture),
            typeof(Card), typeof(Item), typeof(BoosterPack), typeof(CardPvPStats), typeof(WishlistObject),
            typeof(ExpContainer), typeof(Figure), typeof(Tag), typeof(LazyPlayer),
        };

        private static readonly JsonSerializerSettings JsonSettings = new() { ReferenceLoopHandling = ReferenceLoopHandling.Ignore };

        public static async Task<Result> MoveAsync(DatabaseContext db, ulong fromId, ulong toId, ulong devId, DateTime now)
        {
            if (fromId == toId)
                return Fail(Failure.SameAccount, "Konto źródłowe i docelowe to to samo konto.");
            if (fromId == BotAccount || toId == BotAccount || fromId == 0 || toId == 0)
                return Fail(Failure.ProtectedAccount, "Tego konta nie można przenosić ani nadpisywać.");
            if (!await db.Users.AsQueryable().AnyAsync(x => x.Id == fromId))
                return Fail(Failure.MissingSource, $"W bazie nie ma konta `{fromId}`.");

            return await InTransactionAsync(db, async () =>
            {
                var moved = await db.CountCardsAsync(fromId);
                var backup = await TakeBackupAsync(db, toId);
                var replaced = backup?.User.GameDeck?.Cards?.Count ?? 0;
                if (backup != null)
                    await RemoveAccountAsync(db, toId);

                await MoveRowsAsync(db, fromId, toId);

                var transfer = new AccountTransfer { FromId = fromId, ToId = toId, DevId = devId, Date = now, Backup = backup == null ? null : Pack(backup) };
                db.AccountTransfers.Add(transfer);
                await db.SaveChangesAsync();
                return new Result(Failure.None, null, transfer, moved, replaced);
            }, fromId, toId);
        }

        public static async Task<Result> UndoAsync(DatabaseContext db, ulong transferId, DateTime now)
        {
            var transfer = await db.AccountTransfers.AsQueryable().AsNoTracking().FirstOrDefaultAsync(x => x.Id == transferId);
            if (transfer == null)
                return Fail(Failure.UnknownTransfer, $"Nie ma przeniesienia #{transferId}.");
            if (transfer.RevertedAt != null)
                return Fail(Failure.AlreadyUndone, $"Przeniesienie #{transferId} zostało już cofnięte.");
            if (transfer.Date + UndoPeriod < now)
                return Fail(Failure.UndoExpired, $"Przeniesienia #{transferId} nie można już cofnąć, minęło {UndoPeriod.TotalDays:0} dni.");

            var ids = new[] { transfer.FromId, transfer.ToId };
            // compared here, SQLite cannot compare ulong columns
            var later = (await db.AccountTransfers.AsQueryable().AsNoTracking()
                .Where(x => x.RevertedAt == null && (ids.Contains(x.FromId) || ids.Contains(x.ToId))).Select(x => x.Id).ToListAsync())
                .Where(x => x > transfer.Id).DefaultIfEmpty().Max();
            if (later != 0)
                return Fail(Failure.LaterTransfer, $"Najpierw cofnij późniejsze przeniesienie #{later}, które dotyczy tych kont.");
            if (!await db.Users.AsQueryable().AnyAsync(x => x.Id == transfer.ToId))
                return Fail(Failure.MissingTarget, $"Konta `{transfer.ToId}` nie ma już w bazie, nie ma czego oddać.");

            return await InTransactionAsync(db, async () =>
            {
                // the old id may have got a fresh account since, e.g. by writing on the server
                var replaced = await db.CountCardsAsync(transfer.FromId);
                if (await db.Users.AsQueryable().AnyAsync(x => x.Id == transfer.FromId))
                    await RemoveAccountAsync(db, transfer.FromId);

                var moved = await db.CountCardsAsync(transfer.ToId);
                await MoveRowsAsync(db, transfer.ToId, transfer.FromId);

                if (transfer.Backup != null)
                    await RestoreAsync(db, Unpack(transfer.Backup));

                var tracked = await db.AccountTransfers.AsQueryable().FirstAsync(x => x.Id == transfer.Id);
                tracked.RevertedAt = now;
                tracked.Backup = null;
                await db.SaveChangesAsync();
                return new Result(Failure.None, null, tracked, moved, replaced);
            }, transfer.FromId, transfer.ToId, transfer.Backup == null ? 0 : Unpack(transfer.Backup).User.Shinden);
        }

        // the newest first; ordered by date in the query, SQLite cannot order by ulong
        public static async Task<List<Summary>> ListAsync(DatabaseContext db, int count)
            => (await db.AccountTransfers.AsQueryable().AsNoTracking().OrderByDescending(x => x.Date).Take(count)
                .Select(x => new Summary(x.Id, x.FromId, x.ToId, x.DevId, x.Date, x.RevertedAt, x.Backup != null)).ToListAsync())
                .OrderByDescending(x => x.Id).ToList();

        // both accounts are touched at once, so nothing else runs meanwhile
        public static Executor.Executable Job(string name, Func<Task> work) => new Executor.Executable(name, work, 0, Executor.Priority.High);

        // past the undo period the replaced data is not kept any longer
        public static Task<int> ForgetExpiredBackupsAsync(DatabaseContext db, DateTime now)
        {
            var cutoff = now - UndoPeriod;
            return db.AccountTransfers.AsQueryable().Where(x => x.Backup != null && x.Date < cutoff)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Backup, (byte[])null));
        }

        // the Shinden ids of both accounts lead to the Discord ids in the site's cache
        private static async Task<Result> InTransactionAsync(DatabaseContext db, Func<Task<Result>> work, ulong firstId, ulong secondId, ulong otherShinden = 0)
        {
            var shinden = await db.Users.AsQueryable().AsNoTracking().Where(x => x.Id == firstId || x.Id == secondId)
                .Select(x => x.Shinden).ToListAsync();
            shinden.Add(otherShinden);

            db.SuppressTelemetry = true;
            var strategy = db.Database.CreateExecutionStrategy();
            var result = await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync();
                var done = await work();
                await transaction.CommitAsync();
                return done;
            });

            var tags = new List<string> { CacheTags.User(firstId), CacheTags.User(secondId), ContextExtension.PvpPlayersCacheTag };
            tags.AddRange(shinden.Where(x => x != 0).Distinct().Select(CacheTags.UserProfile));
            QueryCache.ExpireTag(tags.ToArray());

            // the saved profile pictures would show the other account's profile
            foreach (var id in new[] { firstId, secondId })
            {
                try { File.Delete($"{Dir.FakeCardsAsProfiles}/{id}.webp"); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            return result;
        }

        private static async Task<Backup> TakeBackupAsync(DatabaseContext db, ulong userId)
        {
            var user = await db.Users.AsQueryable().Where(x => x.Id == userId).Include(x => x.Stats).Include(x => x.SMConfig).Include(x => x.TimeStatuses)
                .Include(x => x.GameDeck).ThenInclude(x => x.Cards).ThenInclude(x => x.Tags)
                .Include(x => x.GameDeck).ThenInclude(x => x.Items).Include(x => x.GameDeck).ThenInclude(x => x.BoosterPacks)
                .Include(x => x.GameDeck).ThenInclude(x => x.PvPStats).Include(x => x.GameDeck).ThenInclude(x => x.Wishes)
                .Include(x => x.GameDeck).ThenInclude(x => x.ExpContainer).Include(x => x.GameDeck).ThenInclude(x => x.Figures)
                .Include(x => x.GameDeck).ThenInclude(x => x.Tags).AsNoTracking().AsSplitQuery().FirstOrDefaultAsync();
            if (user == null)
                return null;

            return new Backup
            {
                User = user,
                ApiKeys = await db.UserApiKeys.AsQueryable().AsNoTracking().Where(x => x.UserId == userId).ToListAsync(),
                Profiles = await db.UserProfiles.AsQueryable().AsNoTracking().Where(x => x.UserId == userId).ToListAsync(),
                Unlocks = await db.ProfileUnlocks.AsQueryable().AsNoTracking().Where(x => x.UserId == userId).ToListAsync(),
                Pictures = await db.ProfilePictures.AsQueryable().AsNoTracking().Where(x => x.UserId == userId).ToListAsync(),
                Defeats = await db.PvpDefeats.AsQueryable().AsNoTracking().Where(x => x.UserId == userId || x.AttackerId == userId).ToListAsync(),
                Lazy = await db.LazyPlayers.AsQueryable().AsNoTracking().Where(x => x.UserId == userId).ToListAsync(),
            };
        }

        // the rows that point at the user go with it (cascade); the files of its pictures stay, a backup still refers to them
        private static async Task RemoveAccountAsync(DatabaseContext db, ulong userId)
        {
            var deck = await db.GameDecks.AsQueryable().AsNoTracking().Include(x => x.Wishes).FirstOrDefaultAsync(x => x.Id == userId);
            if (deck != null && !deck.WishlistIsPrivate)
            {
                await db.ChangeWishlistCountsAsync(deck.Wishes, -1);
                await db.SaveChangesAsync();
            }

            await db.PvpDefeats.AsQueryable().Where(x => x.UserId == userId || x.AttackerId == userId).ExecuteDeleteAsync();
            await db.Users.AsQueryable().Where(x => x.Id == userId).ExecuteDeleteAsync();
        }

        // The user and deck rows are copied under the new id, everything pointing at them is switched over and the
        // old rows are removed; the target id must be free. Found from the model, so a new table cannot be missed.
        private static async Task MoveRowsAsync(DatabaseContext db, ulong fromId, ulong toId)
        {
            var users = db.Model.FindEntityType(typeof(User));
            var decks = db.Model.FindEntityType(typeof(GameDeck));
            var sql = db.GetService<ISqlGenerationHelper>();

            await CopyRowAsync(db, sql, users, fromId, toId, new() { [nameof(User.Id)] = toId, [nameof(User.LeftAt)] = null });
            await CopyRowAsync(db, sql, decks, fromId, toId, new() { [nameof(GameDeck.Id)] = toId, [nameof(GameDeck.UserId)] = toId });

            var foreignKeys = db.Model.GetEntityTypes().SelectMany(x => x.GetForeignKeys())
                .Where(x => (x.PrincipalEntityType == users || x.PrincipalEntityType == decks) && x.DeclaringEntityType != decks);
            foreach (var key in foreignKeys)
            {
                var table = StoreObjectIdentifier.Table(key.DeclaringEntityType.GetTableName(), key.DeclaringEntityType.GetSchema());
                var column = sql.DelimitIdentifier(key.Properties.Single().GetColumnName(table));
                var update = $"UPDATE {sql.DelimitIdentifier(table.Name, table.Schema)} SET {column} = {{0}} WHERE {column} = {{1}}";
                await db.Database.ExecuteSqlRawAsync(update, toId, fromId);
            }

            await db.PvpDefeats.AsQueryable().Where(x => x.UserId == fromId).ExecuteUpdateAsync(s => s.SetProperty(x => x.UserId, toId));
            await db.PvpDefeats.AsQueryable().Where(x => x.AttackerId == fromId).ExecuteUpdateAsync(s => s.SetProperty(x => x.AttackerId, toId));

            await db.GameDecks.AsQueryable().Where(x => x.Id == fromId).ExecuteDeleteAsync();
            await db.Users.AsQueryable().Where(x => x.Id == fromId).ExecuteDeleteAsync();
        }

        private static Task<int> CopyRowAsync(DatabaseContext db, ISqlGenerationHelper sql, IEntityType type, ulong fromId, ulong toId, Dictionary<string, ulong?> replaced)
        {
            var table = StoreObjectIdentifier.Table(type.GetTableName(), type.GetSchema());
            var properties = type.GetProperties().Where(x => x.GetComputedColumnSql() == null).ToList();
            var columns = string.Join(", ", properties.Select(x => sql.DelimitIdentifier(x.GetColumnName(table))));
            var values = string.Join(", ", properties.Select(x => !replaced.TryGetValue(x.Name, out var value)
                ? sql.DelimitIdentifier(x.GetColumnName(table)) : value == null ? "NULL" : "{0}"));
            var key = sql.DelimitIdentifier(type.FindPrimaryKey().Properties.Single().GetColumnName(table));
            var name = sql.DelimitIdentifier(table.Name, table.Schema);

            var insert = $"INSERT INTO {name} ({columns}) SELECT {values} FROM {name} WHERE {key} = {{1}}";
            return db.Database.ExecuteSqlRawAsync(insert, toId, fromId);
        }

        private static async Task RestoreAsync(DatabaseContext db, Backup backup)
        {
            var deck = backup.User.GameDeck;
            if (deck != null)
            {
                // the base tags (favourite, gallery...) belong to the bot's deck, the cards only refer to them
                deck.Tags ??= new List<Tag>();
                var own = deck.Tags.ToDictionary(x => x.Id);
                var cards = deck.Cards ?? new List<Card>();
                var otherIds = cards.SelectMany(x => x.Tags ?? new List<Tag>()).Select(x => x.Id).Where(x => !own.ContainsKey(x)).Distinct().ToList();
                var others = await db.Tags.AsQueryable().Where(x => otherIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id);
                foreach (var card in cards)
                {
                    card.Tags = (card.Tags ?? new List<Tag>()).Select(x => own.TryGetValue(x.Id, out var tag) ? tag : others.GetValueOrDefault(x.Id))
                        .Where(x => x != null).ToList();
                }
            }

            db.Users.Add(backup.User);
            db.UserApiKeys.AddRange(backup.ApiKeys);
            db.UserProfiles.AddRange(backup.Profiles);
            db.ProfileUnlocks.AddRange(backup.Unlocks);
            db.ProfilePictures.AddRange(backup.Pictures);
            db.PvpDefeats.AddRange(backup.Defeats);
            db.LazyPlayers.AddRange(backup.Lazy ?? new());

            if (deck != null && !deck.WishlistIsPrivate && deck.Wishes != null)
                await db.ChangeWishlistCountsAsync(deck.Wishes, 1);

            await db.SaveChangesAsync();
        }

        public static byte[] Pack(Backup backup)
        {
            var json = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(backup, JsonSettings));
            using var output = new MemoryStream();
            using (var zip = new GZipStream(output, CompressionLevel.Optimal))
                zip.Write(json, 0, json.Length);
            return output.ToArray();
        }

        public static Backup Unpack(byte[] data)
        {
            using var input = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
            using var reader = new StreamReader(input, Encoding.UTF8);
            return JsonConvert.DeserializeObject<Backup>(reader.ReadToEnd(), JsonSettings);
        }
    }
}
