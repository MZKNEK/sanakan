using Sanakan.Simulation.FakeDiscord;

namespace Sanakan.Simulation;

// How to send each command the production logs show: the channel its precondition wants and plausible arguments
// built from the player's sampled state. Commands missing here are left out of the mix.
public static class CommandCatalog
{
    // FollowUp is sent by the same player in the same channel a moment later, without the prefix (session input)
    public sealed record Template(ChannelKind Channel, Func<Context, string> Text, Func<Context, string> FollowUp = null);

    public sealed class Context
    {
        public SimUser User { get; init; }
        public World World { get; init; }
        public Random Random { get; init; }

        public string Card => User.Cards.Count > 0 ? User.Cards[Random.Next(User.Cards.Count)].ToString() : Random.Next(1, 900000).ToString();
        public string ExpeditionCard => User.ExpeditionCards.Count > 0 ? User.ExpeditionCards[Random.Next(User.ExpeditionCards.Count)].ToString() : Card;
        public string Item => Random.Next(1, Math.Max(1, Math.Min(User.Items, 30)) + 1).ToString();
        public string OtherPlayer => $"<@{World.Users[Random.Next(Math.Min(300, World.Users.Count))].Id}>";
        public string Character => Random.Next(1, 20001).ToString();
        // FakeShinden's titles
        public string Title => Random.Next(1000, 1500).ToString();
    }

    private static Template T(ChannelKind channel, Func<Context, string> text) => new(channel, text);
    private static Template T(ChannelKind channel, string text) => new(channel, _ => text);

    public static readonly IReadOnlyDictionary<string, Template> Templates = new Dictionary<string, Template>
    {
        ["użyj"] = T(ChannelKind.Waifu, c => $"użyj {c.Item} {c.Card}"),
        ["wyprawa koniec"] = T(ChannelKind.Fight, c => $"wyprawa koniec {c.ExpeditionCard}"),
        ["pojedynek"] = T(ChannelKind.Duel, "pojedynek"),
        ["rewanże"] = T(ChannelKind.Command, "rewanże"),
        ["rewanż"] = T(ChannelKind.Duel, "rewanż 1"),
        ["karta+"] = T(ChannelKind.Command, "karta+"),
        ["ulepsz"] = T(ChannelKind.Waifu, c => $"ulepsz {c.Card}"),
        ["czarny rynek"] = T(ChannelKind.Waifu, c => $"czarny rynek {c.Card}"),
        ["zaskórniaki"] = T(ChannelKind.Command, "zaskórniaki"),
        ["wyprawa"] = T(ChannelKind.Fight, c => $"wyprawa n {c.Card}"),
        ["rynek"] = T(ChannelKind.Waifu, c => $"rynek {c.Card}"),
        ["oznacz"] = T(ChannelKind.Waifu, c => $"oznacz Wymiana {c.Card} {c.Card}"),
        ["drobne"] = T(ChannelKind.Command, "drobne"),
        ["misje"] = T(ChannelKind.Command, "misje"),
        ["pakiet"] = T(ChannelKind.Waifu, c => c.Random.Next(2) == 0 ? "pakiet" : "pakiet 1"),
        ["druciarstwo"] = T(ChannelKind.Waifu, "druciarstwo 1"),
        ["przedmioty"] = T(ChannelKind.Waifu, "przedmioty"),
        ["ofiaruj"] = T(ChannelKind.Waifu, c => $"ofiaruj {c.Card}"),
        ["kto chce"] = T(ChannelKind.Waifu, c => $"kto chce {c.Card}"),
        ["kto chce postać"] = T(ChannelKind.Waifu, c => $"kto chce postać {c.Character}"),
        ["kto chce anime"] = T(ChannelKind.Waifu, c => $"kto chce anime {c.Title}"),
        ["kto"] = T(ChannelKind.Waifu, c => $"kto {c.Character}"),
        ["waifu"] = T(ChannelKind.Waifu, c => $"waifu {c.Card}"),
        ["użyjbk"] = T(ChannelKind.Waifu, c => $"użyjbk {c.Item} 1"),
        ["zniszcz"] = T(ChannelKind.Waifu, c => $"zniszcz {c.Card}"),
        ["uwolnij"] = T(ChannelKind.Waifu, c => $"uwolnij {c.Card}"),
        ["loteria"] = T(ChannelKind.Waifu, "loteria 1"),
        ["talia"] = T(ChannelKind.Waifu, "talia"),
        ["linia"] = T(ChannelKind.Waifu, c => $"linia {c.Card} {(c.Random.Next(3) switch { 0 => "przód", 1 => "tył", _ => "auto" })}"),
        ["klatka"] = T(ChannelKind.Waifu, "klatka"),
        ["wyprawa status"] = T(ChannelKind.Fight, "wyprawa status"),
        ["jestem grubym leniem"] = T(ChannelKind.Fight, "jestem grubym leniem"),
        ["karcianka"] = T(ChannelKind.Waifu, "karcianka"),
        ["harem"] = T(ChannelKind.Waifu, c => c.Random.Next(3) switch { 0 => "harem", 1 => "harem atak", _ => "harem tag Wymiana" }),
        ["życzenia filtr"] = T(ChannelKind.Waifu, c => $"życzenia filtr {c.OtherPlayer}"),
        ["karta"] = T(ChannelKind.Waifu, c => $"karta {c.Card}"),
        ["życzenia"] = T(ChannelKind.Waifu, "życzenia"),
        ["oznacz puste"] = T(ChannelKind.Waifu, "oznacz puste Wymiana"),
        ["rzut"] = T(ChannelKind.Command, c => $"rzut {(c.Random.Next(2) == 0 ? "orzeł" : "reszka")} {c.Random.Next(1, 21)}"),
        ["wymiana"] = new(ChannelKind.Market, c => $"wymiana {c.OtherPlayer}", c => $"dodaj {c.Card} {c.Card}"),
        ["wymiana+"] = T(ChannelKind.Market, c =>
        {
            var other = c.World.Users[c.Random.Next(Math.Min(300, c.World.Users.Count))];
            var wanted = other.Cards.Count > 0 ? other.Cards[c.Random.Next(other.Cards.Count)].ToString() : "-";
            return $"wymiana+ <@{other.Id}> {c.Card} {wanted}";
        }),
        ["oferta"] = T(ChannelKind.Market, c =>
        {
            var other = c.World.Users[c.Random.Next(Math.Min(300, c.World.Users.Count))];
            var wanted = other.Cards.Count > 0 ? other.Cards[c.Random.Next(other.Cards.Count)].ToString() : "-";
            return $"oferta <@{other.Id}> {c.Card} {wanted}";
        }),
        ["oferta zmień"] = T(ChannelKind.Market, c => $"oferta zmień {c.Random.Next(1, 40)} {c.Card} -"),
        ["oferta pokaż"] = T(ChannelKind.Market, c => $"oferta pokaż {c.Random.Next(1, 40)}"),
        ["oferta przyjmij"] = T(ChannelKind.Market, c => $"oferta przyjmij {c.Random.Next(1, 40)}"),
        ["oferta odrzuć"] = T(ChannelKind.Market, c => $"oferta odrzuć {c.Random.Next(1, 40)}"),
        ["oferty"] = T(ChannelKind.Command, "oferty"),
        ["rózga"] = T(ChannelKind.Waifu, c => c.Random.Next(2) == 0 ? $"rózga {c.Character}" : "rózga \"Ala Nowak\" \"Opowieść\" https://example.com/ala"),
        ["rózga wycofaj"] = T(ChannelKind.Waifu, c => $"rózga wycofaj {c.Random.Next(1, 40)}"),
        ["rózgi"] = T(ChannelKind.Waifu, "rózgi"),
        ["barter"] = T(ChannelKind.Waifu, c => $"barter {c.Item}:1"),
        ["strona"] = T(ChannelKind.Command, "strona"),
        ["ilea"] = T(ChannelKind.Command, "ilea"),
        ["ilem"] = T(ChannelKind.Command, "ilem"),
        ["portfel"] = T(ChannelKind.Command, "portfel"),
        ["profil"] = T(ChannelKind.Command, "profil"),
        ["konfiguracja profilu domyślny"] = T(ChannelKind.Command, c => c.Random.Next(2) == 0 ? "konfiguracja profilu domyślny" : "konfiguracja profilu domyślny tak"),
        ["karta obrazek"] = T(ChannelKind.Command, c => $"karta obrazek {c.Card}"),
        ["żdodaj"] = T(ChannelKind.Waifu, c => $"żdodaj postać {c.Character}"),
        ["karcianka-"] = T(ChannelKind.Command, "karcianka-"),
        ["poświęć"] = T(ChannelKind.Waifu, c => $"poświęć {c.Card} {c.Card}"),
        ["wyzwól"] = T(ChannelKind.Waifu, c => c.Random.Next(2) == 0 ? $"wyzwól {c.Card}" : $"wyzwól {c.Card} {c.Card} {c.Card}"),
        ["kolor strony"] = T(ChannelKind.Waifu, c => $"kolor strony #{c.Random.Next(0x1000000):x6}"),
        ["pozycja tła strony"] = T(ChannelKind.Waifu, c => $"pozycja tła strony {c.Random.Next(101)}"),
        // the image link is probed on the internet unless its host is refused, so the simulation sends a refused one
        ["tło strony"] = T(ChannelKind.Waifu, "tło strony https://example.com/tlo.png"),
        ["koszary"] = T(ChannelKind.Waifu, "koszary"),
        ["pomoc"] = T(ChannelKind.Command, "pomoc"),
        ["idp"] = T(ChannelKind.Command, "idp"),
        ["jakie"] = T(ChannelKind.Waifu, c => $"jakie {c.Title} nie tak"),
        ["czego brak"] = T(ChannelKind.Waifu, c => $"czego brak {c.Title} tak"),
        ["ulubione"] = T(ChannelKind.Waifu, "ulubione"),
        ["subskrypcje"] = T(ChannelKind.Command, "subskrypcje"),
        ["konfiguracja profilu"] = T(ChannelKind.Command, "konfiguracja profilu"),
    };
}
