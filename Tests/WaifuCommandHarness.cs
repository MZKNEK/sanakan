using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Discord;
using Discord.Commands;
using Discord.WebSocket;
using Moq;
using Sanakan.Config.Model;
using Sanakan.Database;
using Sanakan.Services.Executor;
using Sanakan.Services.PocketWaifu;
using WaifuModule = Sanakan.Modules.PocketWaifu;

namespace Artifacts
{
    // runs PocketWaifu commands against a SQLite file and returns the reply embed's text
    public sealed class WaifuCommandHarness : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"sanakan-command-{Guid.NewGuid():N}.db");
        private readonly DiscordSocketClient _client = new DiscordSocketClient();
        private readonly LocalHttpServer _shindenServer;

        // the random character pool; everything else on Shinden answers 404, so character info and seasons are missing
        public List<(ulong Id, string Name)> Pool { get; } = new List<(ulong, string)>();

        // title id -> relations rows answered by title/{id}/characters
        public Dictionary<ulong, Newtonsoft.Json.Linq.JArray> TitleCharacters { get; } = new Dictionary<ulong, Newtonsoft.Json.Linq.JArray>();
        // titles answered with 500 by title/{id}/characters
        public HashSet<ulong> FailingTitles { get; } = new HashSet<ulong>();
        // title id -> title object answered by title/{id}/info
        public Dictionary<ulong, Newtonsoft.Json.Linq.JObject> TitleInfos { get; } = new Dictionary<ulong, Newtonsoft.Json.Linq.JObject>();
        // titles answered with 500 by title/{id}/info
        public HashSet<ulong> FailingTitleInfos { get; } = new HashSet<ulong>();
        // character id -> "first last" name answered by character/{id}
        public Dictionary<ulong, string> Characters { get; } = new Dictionary<ulong, string>();
        // shinden user id -> name answered by users/by-ids; while empty the names answer 404
        public Dictionary<ulong, string> UserNames { get; } = new Dictionary<ulong, string>();
        public int TitleCharactersRequests => _titleCharactersRequests;
        private int _titleCharactersRequests;

        public FixedTime Time { get; } = new FixedTime();
        public FakeConfig Config { get; } = new FakeConfig();
        public TagHelper Tags { get; private set; }

        public WaifuCommandHarness()
        {
            _shindenServer = new LocalHttpServer(async ctx =>
            {
                if (ctx.Request.Url.AbsolutePath.Contains("/character/flat-list") && Pool.Count > 0)
                {
                    var list = new Newtonsoft.Json.Linq.JArray(Pool.Select(x => new Newtonsoft.Json.Linq.JObject
                    {
                        ["c"] = x.Id, ["p"] = x.Id, ["f"] = x.Name, ["l"] = "", ["t"] = "Seria", ["n"] = x.Id,
                    }));
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(list.ToString()));
                }
                else if (System.Text.RegularExpressions.Regex.Match(ctx.Request.Url.AbsolutePath, @"/character/(\d+)$") is { Success: true } ch
                    && Characters.TryGetValue(ulong.Parse(ch.Groups[1].Value), out var characterName))
                {
                    ctx.Response.ContentType = "application/json";
                    var names = characterName.Split(' ', 2);
                    var body = new Newtonsoft.Json.Linq.JObject { ["character_id"] = ch.Groups[1].Value, ["first_name"] = names[0], ["last_name"] = names.Length > 1 ? names[1] : "" };
                    await ctx.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(body.ToString()));
                }
                else if (System.Text.RegularExpressions.Regex.Match(ctx.Request.Url.AbsolutePath, @"/title/(\d+)/characters$") is { Success: true } m)
                {
                    System.Threading.Interlocked.Increment(ref _titleCharactersRequests);
                    var title = ulong.Parse(m.Groups[1].Value);
                    if (FailingTitles.Contains(title))
                        ctx.Response.StatusCode = 500;
                    else if (TitleCharacters.TryGetValue(title, out var relations))
                    {
                        ctx.Response.ContentType = "application/json";
                        var body = new Newtonsoft.Json.Linq.JObject { ["relations"] = relations };
                        await ctx.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(body.ToString()));
                    }
                    else
                        ctx.Response.StatusCode = 404;
                }
                else if (System.Text.RegularExpressions.Regex.Match(ctx.Request.Url.AbsolutePath, @"/title/(\d+)/info$") is { Success: true } failing
                    && FailingTitleInfos.Contains(ulong.Parse(failing.Groups[1].Value)))
                {
                    ctx.Response.StatusCode = 500;
                }
                else if (System.Text.RegularExpressions.Regex.Match(ctx.Request.Url.AbsolutePath, @"/title/(\d+)/info$") is { Success: true } info
                    && TitleInfos.TryGetValue(ulong.Parse(info.Groups[1].Value), out var title))
                {
                    ctx.Response.ContentType = "application/json";
                    var body = new Newtonsoft.Json.Linq.JObject { ["title"] = title };
                    await ctx.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(body.ToString()));
                }
                else if (ctx.Request.Url.AbsolutePath.EndsWith("/users/by-ids") && UserNames.Count > 0)
                {
                    var items = new Newtonsoft.Json.Linq.JArray(ctx.Request.QueryString["ids"].Split(',').Select(ulong.Parse)
                        .Where(UserNames.ContainsKey).Select(x => new Newtonsoft.Json.Linq.JObject { ["id"] = x, ["name"] = UserNames[x], ["avatar"] = Newtonsoft.Json.Linq.JValue.CreateNull() }));
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(new Newtonsoft.Json.Linq.JObject { ["items"] = items }.ToString()));
                }
                else
                {
                    ctx.Response.StatusCode = 404;
                }
                ctx.Response.Close();
            });
            Config.Model.DatabaseProvider = DatabaseProvider.Sqlite;
            Config.Model.ConnectionString = $"Data Source={_path}";
            var client = Sanakan.ShindenCompat.ShindenClient.Create(new ConfigShinden { Token = "token", UserAgent = "tests",
                Marmolade = "marmolade", BaseUri = _shindenServer.BaseUrl }, null, null, TimeSpan.FromSeconds(5));
            Shinden = new Sanakan.Services.Shinden(client, null, null, new ListLogger(), Time);
        }

        public Sanakan.Services.Shinden Shinden { get; }

        public DatabaseContext Open() => new DatabaseContext(Config);

        public async Task<DatabaseContext> CreateAsync()
        {
            var db = Open();
            db.EnsureReady();
            Tags = await TagHelper.CreateAsync(db, Time);
            return db;
        }

        public Sanakan.Services.Session.SessionManager NewSessions() => new Sanakan.Services.Session.SessionManager(_client, Mock.Of<IExecutor>(), new ListLogger());

        public async Task<string> RunAsync(ulong caller, Func<WaifuModule, Task> command, Waifu waifu = null, Sanakan.Services.Session.SessionManager sessions = null,
            IExecutor executor = null, Sanakan.Services.ImageProcessing img = null)
        {
            waifu ??= new Waifu(null, null, null, new ListLogger(), null, null, null, Time, Shinden, Tags, Config);
            var module = new WaifuModule(waifu, null, new ListLogger(), new Lottery(Shinden),
                sessions ?? NewSessions(), Config, executor, null, Time, img, Shinden, Tags, new Expedition(Time))
            {
                Config = Config,
                Logger = new ListLogger(),
            };
            return await RunInContextAsync(caller, module, () => command(module));
        }

        public async Task<string> RunDebugAsync(ulong caller, Func<Sanakan.Modules.Debug, Task> command)
        {
            var waifu = new Waifu(null, null, null, new ListLogger(), null, null, null, Time, Shinden, Tags, Config);
            var module = new Sanakan.Modules.Debug(waifu, null, null, null, Config, null, null, Time, null, null, null, null, Shinden, null)
            {
                Config = Config,
                Logger = new ListLogger(),
            };
            return await RunInContextAsync(caller, module, () => command(module));
        }

        private async Task<string> RunInContextAsync(ulong caller, ModuleBase<SocketCommandContext> module, Func<Task> command)
        {
            var channel = new Mock<ISocketMessageChannel>();
            channel.SetReturnsDefault(Task.FromResult(Mock.Of<IUserMessage>()));
            var context = new SocketCommandContext(_client, SocketTestObjects.Message(SocketTestObjects.User(caller), ".cmd", channel.Object));
            typeof(ModuleBase<SocketCommandContext>).GetProperty("Context").SetValue(module, context);

            await command();

            // some replies are sent in the background
            for (var i = 0; i < 100 && !Replies(channel).Any(); i++)
                await Task.Delay(20);
            return string.Join("\n", Replies(channel));
        }

        private static IEnumerable<string> Replies(Mock<ISocketMessageChannel> channel)
            => channel.Invocations.ToList().Where(x => x.Method.Name == "SendMessageAsync").SelectMany(x => x.Arguments).OfType<Embed>().Select(x => x.Description);

        public void Dispose()
        {
            _client.Dispose();
            _shindenServer.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(_path); } catch (IOException) { }
        }
    }
}
