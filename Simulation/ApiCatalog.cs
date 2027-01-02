using Sanakan.Simulation.FakeDiscord;

namespace Sanakan.Simulation;

// The bot's web API as the site and the players call it. MixKey is the route as the traffic mix names it (hourly API
// reports or the logged writes), its weight there drives --api; every template can be forced in with --extra api:name.
public static class ApiCatalog
{
    public enum Auth { Player, Site }

    // GivesPacks/NeedsPacks: opening goes to players the simulation gave packs to, most random players have none;
    // Idempotent: the request carries a new Idempotency-Key, which these routes require
    public sealed record Template(string MixKey, HttpMethod Method, Auth Auth, Func<Context, string> Path, Func<Context, string> Body = null, bool NeedsShinden = false,
        bool GivesPacks = false, bool NeedsPacks = false, bool Idempotent = false);

    public sealed class Context
    {
        public SimUser User { get; init; }
        // another random player, for the routes about two players (offers, matches)
        public SimUser Partner { get; init; }
        public ulong Shinden { get; init; }
        public Random Random { get; init; }
    }

    private static readonly Func<Context, string> SeasonPack = c => c.Random.Next(2) == 0
        ? "[{\"name\":\"Symulacja\",\"count\":2,\"pool\":{\"type\":\"Season\"}}]"
        : "[{\"name\":\"Symulacja\",\"count\":2,\"pool\":{\"type\":\"Season\",\"season\":\"2026-summer\"}}]";

    private static readonly Func<Context, string> Pack = _ => "[{\"name\":\"Symulacja\",\"count\":1,\"rarityExcluded\":[1],\"pool\":{\"type\":\"Random\"}}]";

    // the sorts players use most (picture, power, id, character, fatigue, curse) and a few others, sometimes with a
    // default tag (1 favourite, 2 gallery, 4 exchange) or a text; reverse direction half of the time
    private static readonly string[] Sorts = { "picture", "picture", "cardPower", "id", "characterId", "fatigue", "curse", "rarity", "relation", "title" };

    private static string CardFilter(Context c, bool text)
    {
        var sort = Sorts[c.Random.Next(Sorts.Length)] + (c.Random.Next(2) == 0 ? "Des" : "");
        var tag = c.Random.Next(4) == 0 ? $"[{{\"id\":{new[] { 1, 2, 4 }[c.Random.Next(3)]},\"name\":\"x\"}}]" : "null";
        var search = text && c.Random.Next(3) == 0 ? $"\"{new[] { "rem", "naruto", "a", "zzqx" }[c.Random.Next(4)]}\"" : "null";
        return $"{{\"orderBy\":\"{sort}\",\"searchText\":{search},\"includeTags\":{tag},\"filterTagsMethod\":\"and\"}}";
    }

    // only for --extra: a MixKey the traffic mix does not have, so the route's mix rate stays with api:total-cards
    private static Template RarityPage(bool search) => new($"extra total cards by rarity{(search ? " with search" : "")}", HttpMethod.Post, Auth.Site,
        c => $"api/Waifu/total/cards/{(c.Random.Next(4) == 0 ? 500 : 0)}/50", c =>
        {
            var sort = c.Random.Next(2) == 0 ? "rarity" : "rarityDes";
            var text = search ? $"\"{new[] { "rem", "naruto", "zzqx" }[c.Random.Next(3)]}\"" : "null";
            return $"{{\"orderBy\":\"{sort}\",\"searchText\":{text},\"includeTags\":null,\"filterTagsMethod\":\"and\"}}";
        });

    // a ready layout, sometimes with paid options, so the quote has something to price
    private static string LayersBody(Context c)
    {
        var accent = c.Random.Next(2) == 0 ? "\"accent\":\"#4fc3e8\",\"panels\":\"glass\"," : "";
        return $"{{\"v\":1,{accent}\"layers\":[{{\"t\":\"anime\",\"id\":1,\"x\":16,\"y\":182}},{{\"t\":\"manga\",\"id\":2,\"x\":16,\"y\":328}},"
            + "{\"t\":\"cards\",\"id\":3,\"x\":368,\"y\":182},{\"t\":\"rank\",\"id\":4,\"x\":163,\"y\":135}]}";
    }

    private static string OfferBody(Context c)
    {
        var partner = c.Partner ?? c.User;
        var give = c.User.Cards.Count > 0 ? c.User.Cards[c.Random.Next(c.User.Cards.Count)].ToString() : "";
        var take = partner.Cards.Count > 0 ? partner.Cards[c.Random.Next(partner.Cards.Count)].ToString() : "";
        return $"{{\"partner\":\"{partner.Id}\",\"give\":[{give}],\"take\":[{take}]}}";
    }

    private static ulong OwnCard(Context c) => c.User.Cards.Count > 0 ? c.User.Cards[c.Random.Next(c.User.Cards.Count)] : 1;

    private static Template Player(string path) => new($"GET api/waifu/{path}", HttpMethod.Get, Auth.Player, _ => $"api/waifu/{path}");

    // the site asks for the image of a card it shows; a player without sampled cards asks for a card that does not exist
    private static string CardImage(Context c)
    {
        var id = c.User.Cards.Count > 0 ? c.User.Cards[c.Random.Next(c.User.Cards.Count)] : 1;
        var type = new[] { "", "", "?type=profile", "?type=small" }[c.Random.Next(4)];
        return $"api/Waifu/card/{id}{type}";
    }

    public static readonly IReadOnlyDictionary<string, Template> Templates = new Dictionary<string, Template>
    {
        ["api:limits"] = Player("limits"),
        ["api:missions"] = Player("missions"),
        ["api:items"] = Player("items"),
        ["api:deck"] = Player("deck"),
        ["api:figures"] = Player("figures"),
        ["api:boosterpacks"] = Player("boosterpacks"),
        ["api:wishlist"] = Player("wishlist"),
        ["api:tags"] = Player("tags"),
        ["api:pack-open"] = new("POST api/Waifu/boosterpack/open/{packNumber}", HttpMethod.Post, Auth.Player,
            _ => "api/Waifu/boosterpack/open/1", NeedsPacks: true, Idempotent: true),
        ["api:give-packs"] = new("POST /api/waifu/discord/{n}/boosterpack", HttpMethod.Post, Auth.Site,
            c => $"api/Waifu/discord/{c.User.Id}/boosterpack", Pack, GivesPacks: true, Idempotent: true),
        ["api:give-packs-shinden"] = new("POST /api/waifu/shinden/{n}/boosterpack", HttpMethod.Post, Auth.Site,
            c => $"api/Waifu/shinden/{c.Shinden}/boosterpack", Pack, NeedsShinden: true, Idempotent: true),
        // the site opens the packs it grants in the background and picks the result up under the key
        ["api:open-packs-shinden"] = new("POST /api/waifu/shinden/{n}/boosterpack/open", HttpMethod.Post, Auth.Site,
            c => $"api/Waifu/shinden/{c.Shinden}/boosterpack/open", Pack, NeedsShinden: true, Idempotent: true),
        // only for --extra: packs drawn from the current season or one asked for by key
        ["api:open-packs-season"] = new("extra open season packs", HttpMethod.Post, Auth.Site,
            c => $"api/Waifu/shinden/{c.Shinden}/boosterpack/open", SeasonPack, NeedsShinden: true, Idempotent: true),
        ["api:tc-shinden"] = new("PUT /api/user/shinden/{n}/tc", HttpMethod.Put, Auth.Site,
            c => $"api/User/shinden/{c.Shinden}/tc", _ => "1", NeedsShinden: true, Idempotent: true),
        // only for --extra: a new route the traffic mix does not have yet
        ["api:deck-card"] = new("extra set card active", HttpMethod.Put, Auth.Player,
            c => $"api/Waifu/deck/card/{(c.User.Cards.Count > 0 ? c.User.Cards[c.Random.Next(c.User.Cards.Count)] : 1)}",
            c => c.Random.Next(2) == 0 ? "true" : "false"),
        ["api:card-image"] = new("GET api/Waifu/card/{id}", HttpMethod.Get, Auth.Site, CardImage),
        ["api:user"] = new("GET api/User/discord/{id}", HttpMethod.Get, Auth.Site, c => $"api/User/discord/{c.User.Id}"),
        ["api:user-shinden"] = new("GET api/User/shinden/{id}", HttpMethod.Get, Auth.Site, c => $"api/User/shinden/{c.Shinden}", NeedsShinden: true),
        ["api:user-cards"] = new("POST api/Waifu/user/{id}/cards/{offset}/{count}", HttpMethod.Post, Auth.Site,
            c => $"api/Waifu/user/{c.Shinden}/cards/{(c.Random.Next(4) == 0 ? 50 : 0)}/50", c => CardFilter(c, false), NeedsShinden: true),
        ["api:total-cards"] = new("POST api/Waifu/total/cards/{offset}/{count}", HttpMethod.Post, Auth.Site,
            c => $"api/Waifu/total/cards/{(c.Random.Next(4) == 0 ? 500 : 0)}/50", c => CardFilter(c, true)),
        // the rarity sort over all cards has its own index, a text search has to keep off it
        ["api:total-cards-rarity"] = RarityPage(false),
        ["api:total-cards-rarity-search"] = RarityPage(true),
        // they end the bot, only for checking its exit code (ExitCodes.Update, ExitCodes.Stop)
        ["api:debug-update"] = new("POST api/Debug/update", HttpMethod.Post, Auth.Site, _ => "api/Debug/update"),
        ["api:debug-kill"] = new("POST api/Debug/kill", HttpMethod.Post, Auth.Site, _ => "api/Debug/kill"),
        // only for --extra: unleashing one or many cards
        ["api:unleash"] = new("extra unleash a card", HttpMethod.Post, Auth.Player, c => $"api/waifu/card/{OwnCard(c)}/unleash"),
        ["api:unleash-many"] = new("extra unleash cards", HttpMethod.Post, Auth.Player, _ => "api/waifu/cards/unleash",
            c => $"[{OwnCard(c)},{OwnCard(c)},{OwnCard(c)}]"),
        // only for --extra: the look of the waifu site profile; the image link has a refused host, as others are probed on the internet
        ["api:site"] = new("extra site look", HttpMethod.Get, Auth.Player, _ => "api/waifu/site"),
        ["api:site-color"] = new("extra site color", HttpMethod.Put, Auth.Player, _ => "api/waifu/site/color", c => $"\"#{c.Random.Next(0x1000000):x6}\""),
        ["api:site-position"] = new("extra site position", HttpMethod.Put, Auth.Player,
            c => c.Random.Next(2) == 0 ? "api/waifu/site/background/position" : "api/waifu/site/foreground/position", c => c.Random.Next(101).ToString()),
        ["api:site-background"] = new("extra site background", HttpMethod.Put, Auth.Player, _ => "api/waifu/site/background", _ => "\"https://example.com/tlo.png\""),
        // only for --extra: card offers and wishlist matches between two players
        ["api:offers"] = new("extra offers", HttpMethod.Get, Auth.Player, _ => "api/waifu/offers"),
        ["api:offer-create"] = new("extra offer create", HttpMethod.Post, Auth.Player, _ => "api/waifu/offers", OfferBody),
        ["api:matches"] = new("extra wishlist matches", HttpMethod.Get, Auth.Player, c => $"api/waifu/matches/{(c.Partner ?? c.User).Id}"),
        // only for --extra: the profile of layers for Profilator
        ["api:layers-catalog"] = new("extra profile catalog", HttpMethod.Get, Auth.Site, _ => "api/Profile/catalog"),
        ["api:layers-editor"] = new("extra profile editor", HttpMethod.Get, Auth.Site, c => $"api/Profile/discord/{c.User.Id}"),
        ["api:layers-quote"] = new("extra profile quote", HttpMethod.Post, Auth.Site, c => $"api/Profile/discord/{c.User.Id}/quote", LayersBody),
        ["api:layers-draw"] = new("extra profile drawn by the bot", HttpMethod.Post, Auth.Site, c => $"api/Profile/discord/{c.User.Id}/preview", LayersBody),
        ["api:layers-image"] = new("extra current profile image", HttpMethod.Get, Auth.Site, c => $"api/Profile/discord/{c.User.Id}/image"),
    };
}
