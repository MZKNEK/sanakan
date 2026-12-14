#pragma warning disable 1591

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Discord;
using Sanakan.Database.Models;
using Sanakan.Services;
using Sanakan.Services.PocketWaifu;

namespace Sanakan.Extensions
{
    public enum DeckPowerStatus
    {
        Ok, TooLow, TooHigh, TooManyCards, NotEnoughtCards
    }

    public static class UserExtension
    {
        public const int MAX_CARDS_IN_DECK = 8;
        // the four strongest maxed ultimate cards and a little room for more
        public const double MAX_DECK_POWER = 300_000;
        public const double MIN_DECK_POWER = 10;

        public static bool SendAnyMsgInMonth(this User u)
            => u.MessagesCnt > u.MessagesCntAtDate;

        public static bool IsCharCounterActive(this User u, DateTime currentTime)
            => currentTime.Month == u.MeasureDate.Month && currentTime.Year == u.MeasureDate.Year;

        public static bool IsPVPSeasonalRankActive(this GameDeck d, DateTime currentTime)
            => currentTime.Month == d.PVPSeasonBeginDate.Month && currentTime.Year == d.PVPSeasonBeginDate.Year;

        public static bool IsPVPSeasonalRankActive(this User u, DateTime currentTime)
            => u.GameDeck.IsPVPSeasonalRankActive(currentTime);

        public static bool MarkActivity(this User u, DateTime currentTime)
        {
            if (u.GameDeck != null)
            {
                u.GameDeck.LastSignificantActivity = currentTime;
                return true;
            }
            return false;
        }

        public static User Default(this User u, ulong id, DateTime creationTime)
        {
            var user = new User
            {
                Id = id,
                Level = 1,
                AcCnt = 0,
                TcCnt = 0,
                ScCnt = 100,
                ExpCnt = 10,
                Shinden = 0,
                Warnings = 0,
                LeftAt = null,
                MessagesCnt = 0,
                CommandsCnt = 0,
                MessagesCntAtDate = 0,
                IsBlacklisted = false,
                CharacterCntFromDate = 0,
                ProfileShadowsOpacity = 0.7f,
                CustomProfileOverlayUrl = null,
                ProfileType = ProfileType.Stats,
                AvatarBorder = AvatarBorder.Base,
                StatsReplacementProfileUri = null,
                PoolType = CharacterPoolType.Anime,
                PremiumCustomProfileOverlayUrl = null,
                TimeStatuses = new List<TimeStatus>(),
                StatsStyleSettings = ProfileSettings.Default,
                BackgroundProfileUri = Dir.GetResource("np/pbg.png"),
                MeasureDate = new DateTime(creationTime.Year, creationTime.Month, 1),
                GameDeck = new GameDeck
                {
                    Id = id,
                    Waifu = 0,
                    CTCnt = 0,
                    Karma = 0,
                    PVPCoins = 0,
                    DeckPower = 0,
                    CardsInDeck = 0,
                    PVPWinStreak = 0,
                    ItemsDropped = 0,
                    PremiumWaifu = 0,
                    GlobalPVPRank = 0,
                    SeasonalPVPRank = 0,
                    CardsInGallery = 10,
                    MaxNumberOfTags = 10,
                    MatachMakingRatio = 0,
                    Tags = new List<Tag>(),
                    ForegroundColor = null,
                    ForegroundPosition = 0,
                    BackgroundPosition = 35,
                    PVPDailyGamesPlayed = 0,
                    MaxNumberOfCards = 1000,
                    TagsOrder = TagsOrder.Id,
                    Items = new List<Item>(),
                    Cards = new List<Card>(),
                    GalleryOrderedIds = null,
                    ExchangeConditions = null,
                    BackgroundImageUrl = null,
                    ForegroundImageUrl = null,
                    WishlistIsPrivate = false,
                    Figures = new List<Figure>(),
                    Wishes = new List<WishlistObject>(),
                    PvPStats = new List<CardPvPStats>(),
                    BoosterPacks = new List<BoosterPack>(),
                    LastSignificantActivity = creationTime,
                    EndOfExpeditionAction = ActionAfterExpedition.Nothing,
                    PVPSeasonBeginDate = new DateTime(creationTime.Year, creationTime.Month, 1),
                    ExpContainer = new ExpContainer
                    {
                        Id = id,
                        ExpCount = 0,
                        Level = ExpContainerLevel.Disabled
                    }
                },
                Stats = new UserStats
                {
                    Hit = 0,
                    Head = 0,
                    Misd = 0,
                    Tail = 0,
                    ScLost = 0,
                    IncomeInSc = 0,
                    RightAnswers = 0,
                    TotalAnswers = 0,
                    UpgaredCards = 0,
                    YamiUpgrades = 0,
                    YatoUpgrades = 0,
                    RaitoUpgrades = 0,
                    ReleasedCards = 0,
                    TurnamentsWon = 0,
                    UpgradedToSSS = 0,
                    UnleashedCards = 0,
                    SacraficeCards = 0,
                    DestroyedCards = 0,
                    WastedTcOnCards = 0,
                    SlotMachineGames = 0,
                    ReversedKarmaCnt = 0,
                    WastedTcOnCookies = 0,
                    OpenedBoosterPacks = 0,
                    LotteryTicketsUsed = 0,
                    WastedPuzzlesOnCards = 0,
                    WastedActivityOnCards = 0,
                    CreatedCardsFromItems = 0,
                    WastedPuzzlesOnCookies = 0,
                    WastedActivityOnCookies = 0,
                    WastedPuzzlesOnCardsReal = 0,
                    OpenedBoosterPacksActivity = 0,
                },
                SMConfig = new SlotMachineConfig
                {
                    PsayMode = 0,
                    Beat = SlotMachineBeat.b1,
                    Rows = SlotMachineSelectedRows.r1,
                    Multiplier = SlotMachineBeatMultiplier.x1,
                }
            };

            user.GameDeck.BoosterPacks.Add(new BoosterPack
            {
                CardCnt = 5,
                MinRarity = Rarity.A,
                Name = "Startowy pakiet",
                IsCardFromPackTradable = true
            });

            return user;
        }

        public static List<TimeStatus> CreateOrGetAllDailyQuests(this User user)
        {
            var quests = new List<TimeStatus>();
            foreach (var type in new TimeStatus().GetDailyQuestTypes())
            {
                var mission = user.TimeStatuses.FirstOrDefault(x => x.Type == type);
                if (mission == null)
                {
                    mission = type.NewTimeStatus();
                    user.TimeStatuses.Add(mission);
                }
                quests.Add(mission);
            }
            return quests;
        }

        public static List<TimeStatus> CreateOrGetAllWeeklyQuests(this User user)
        {
            var quests = new List<TimeStatus>();
            foreach (var type in new TimeStatus().GetWeeklyQuestTypes())
            {
                var mission = user.TimeStatuses.FirstOrDefault(x => x.Type == type);
                if (mission == null)
                {
                    mission = type.NewTimeStatus();
                    user.TimeStatuses.Add(mission);
                }
                quests.Add(mission);
            }
            return quests;
        }

        public const long CardLimitDoubledPriceFrom = 7000;
        public const long CardLimitExponentialPriceFrom = 10000;

        public static long CalculatePriceOfIncMaxCardCount(this GameDeck deck, long count)
        {
            long price = 0;
            for (long i = 0; i < count; i++)
            {
                var step = PriceOfCardLimitStep(deck.MaxNumberOfCards + 100 * i);
                price = price > long.MaxValue - step ? long.MaxValue : price + step;
            }
            return price;
        }

        // the price of +100 starting at the given limit; from the exponential tier on each step doubles the previous one,
        // a price too big for long is long.MaxValue, so nobody can afford it
        public static long PriceOfCardLimitStep(long limit)
        {
            if (limit >= CardLimitExponentialPriceFrom)
            {
                var lastTieredStep = PriceOfCardLimitStep(CardLimitExponentialPriceFrom - 100);
                var doublings = (limit - CardLimitExponentialPriceFrom) / 100 + 1;
                return doublings > 62 || lastTieredStep > long.MaxValue >> (int)doublings ? long.MaxValue : lastTieredStep << (int)doublings;
            }

            // 120 TC for each 100 times (b + 0.2 * (b - 1)) * b, where b is the number of full thousands
            var b = limit / 1000;
            var price = 144 * b * b - 24 * b;
            return limit >= CardLimitDoubledPriceFrom ? 2 * price : price;
        }

        public const int GallerySlotsPerPurchase = 5;
        public const int GallerySlotPrice = 100;

        public const int GalleryRisingPriceFrom = 1000;
        public const int GalleryPriceRisesEvery = 100;
        public const int GalleryPriceMultiplier = 3;

        // the loop ends at the latest once the price stops at long.MaxValue, a few hundred purchases above the rising tier
        public static long CalculatePriceOfIncGallery(this GameDeck deck, uint count)
        {
            long price = 0;
            for (long i = 0; i < count && price != long.MaxValue; i++)
            {
                var step = PriceOfGallerySlots(deck.CardsInGallery + GallerySlotsPerPurchase * i);
                price = price > long.MaxValue - step ? long.MaxValue : price + step;
            }
            return price;
        }

        // the price of the next 5 slots at the given gallery size; from 1000 slots on it triples every 100 slots
        public static long PriceOfGallerySlots(long slots)
        {
            long price = GallerySlotPrice;
            if (slots < GalleryRisingPriceFrom)
                return price;

            var rises = (slots - GalleryRisingPriceFrom) / GalleryPriceRisesEvery + 1;
            for (long i = 0; i < rises; i++)
            {
                if (price > long.MaxValue / GalleryPriceMultiplier)
                    return long.MaxValue;
                price *= GalleryPriceMultiplier;
            }
            return price;
        }

        public static bool CanIncGalleryLimit(this GameDeck deck, uint count)
            => count > 0 && deck.CardsInGallery + (long)GallerySlotsPerPurchase * count <= int.MaxValue;

        // the global rank grows over years
        private const double PVPRankMultiplier = 0.45;
        // a season lasts a month, so the top rank (Konsul) starts at about 15000 points
        private static readonly double SeasonalPVPRankMultiplier = 170 / Math.Sqrt(15000);

        public static string GetRankName(this GameDeck deck) => GetRankName(deck.SeasonalPVPRank, SeasonalPVPRankMultiplier);

        public static string GetGlobalRankName(this GameDeck deck) => GetRankName(deck.GlobalPVPRank, PVPRankMultiplier);

        public const int SeasonRewardPerRank = 100;
        public const int TopRankLevel = 17;

        public static int GetSeasonRankLevel(this GameDeck deck)
            => Math.Min(TopRankLevel, (int)(ExperienceManager.CalculateLevel(deck.SeasonalPVPRank, SeasonalPVPRankMultiplier) / 10));

        public static long GetSeasonReward(this GameDeck deck) => SeasonRewardPerRank * deck.GetSeasonRankLevel();

        // the seasonal rank of a finished season is paid out and cleared, for the defender as well; returns the paid PC
        public static long StartCurrentPvpSeason(this GameDeck deck, DateTime now)
        {
            if (deck.IsPVPSeasonalRankActive(now))
                return 0;

            var reward = deck.GetSeasonReward();
            deck.PVPCoins += reward;
            deck.SeasonalPVPRank = 0;
            deck.PVPSeasonBeginDate = new DateTime(now.Year, now.Month, 1);
            return reward;
        }

        private static string GetRankName(long points, double multiplier)
        {
            switch ((ExperienceManager.CalculateLevel(points, multiplier) / 10))
            {
                case var n when (n >= 17):
                    return "Konsul";

                case 16: return "Praetor";
                case 15: return "Legatus";
                case 14: return "Preafectus classis";
                case 13: return "Praefectus praetoria";
                case 12: return "Tribunus laticavius";
                case 11: return "Prefectus";
                case 10: return "Tribunus angusticlavius";
                case 9: return "Praefectus castorium";
                case 8: return "Primus pilus";
                case 7: return "Primi ordines";
                case 6: return "Centurio";
                case 5: return "Decurio";
                case 4: return "Tesserarius";
                case 3: return "Optio";
                case 2: return "Aquilifier";
                case 1: return "Signifer";

                default:
                    return "Miles gregarius";
            }
        }

        public static bool IsUserActive(this GameDeck deck, DateTime currentTime)
            => deck.IsActive(currentTime) || (deck?.LastSignificantActivity ?? DateTime.MinValue).AddDays(14) >= currentTime;

        public static bool IsActive(this GameDeck deck, DateTime currentTime)
            => (deck?.User?.IsCharCounterActive(currentTime) ?? true) && (deck?.User?.SendAnyMsgInMonth() ?? true);

        public static string GetActiveMark(this GameDeck deck, DateTime currentTime)
            =>  deck.IsUserActive(currentTime) ? "" : " ⚠️";

        public const int MAX_PVP_DAILY_GAMES = 10;

        public static bool ReachedDailyMaxPVPCount(this GameDeck deck)
            => deck.PVPDailyGamesPlayed >= MAX_PVP_DAILY_GAMES;

        public static DeckPowerStatus CanFightPvP(this GameDeck deck)
        {
            if (deck.CardsInDeck > MAX_CARDS_IN_DECK) return DeckPowerStatus.TooManyCards;
            if (deck.CardsInDeck < 1) return DeckPowerStatus.NotEnoughtCards;

            deck.DeckPower = deck.CalculateDeckPower();
            if (deck.DeckPower > deck.GetMaxDeckPower()) return DeckPowerStatus.TooHigh;
            if (deck.DeckPower < deck.GetMinDeckPower()) return DeckPowerStatus.TooLow;
            return DeckPowerStatus.Ok;
        }

        public static bool CanFightPvPs(this GameDeck deck)
            => CanFightPvP(deck) == 0;

        public static bool IsNearPower(this GameDeck candidate, GameDeck player, double factor)
            => candidate.DeckPower >= player.DeckPower / factor && candidate.DeckPower <= player.DeckPower * factor;

        // only a safety net, opponents are matched by MMR
        public const double PvpPowerSafetyFactor = 5;

        public static List<GameDeck> GetPvpOpponentCandidates(this GameDeck player, IReadOnlyCollection<GameDeck> pool, int wanted = 10)
        {
            var allowed = pool.Where(x => x.IsNearPower(player, PvpPowerSafetyFactor)).ToList();
            // without enough decks in the safety range the closest ones are taken, so a far stronger deck does not get the whole pool to farm
            if (allowed.Count < wanted)
                allowed = pool.OrderBy(x => Math.Abs(Math.Log(Math.Max(x.DeckPower, 1) / Math.Max(player.DeckPower, 1)))).Take(wanted).ToList();

            if (allowed.Count <= wanted)
                return allowed;

            // everyone tied with the last of the closest stays, so equal MMR (e.g. new players) does not always give the same opponents
            double MmrDistance(GameDeck x) => Math.Abs(x.MatachMakingRatio - player.MatachMakingRatio);
            var limit = allowed.Select(MmrDistance).OrderBy(x => x).ElementAt(wanted - 1);
            return allowed.Where(x => MmrDistance(x) <= limit).ToList();
        }

        public const double MmrStep = 12;
        private const double MmrScale = 40;

        public static double GetMmrWinChance(this GameDeck deck, GameDeck enemy)
            => 1 / (1 + Math.Pow(10, -(deck.MatachMakingRatio - enemy.MatachMakingRatio) / MmrScale));

        public const int MinPvpCoinsForWin = 60;
        public const int MaxPvpCoinsForWin = 140;
        // fitted on simulated duels: a deck 25% stronger wins about 70% of them
        private const double PvpPowerSlope = 3.8;

        public static double GetPvpWinChance(this GameDeck deck, GameDeck enemy)
            => 1 / (1 + Math.Pow(Math.Max(enemy.DeckPower, 1) / Math.Max(deck.DeckPower, 1), PvpPowerSlope));

        // beating a stronger deck pays more, a draw or a loss gives half of what the win would have;
        // power and MMR count equally, so coins stay as before while opponents are matched by MMR
        public static long GetPVPCoinsFromDuel(this GameDeck deck, GameDeck enemy, FightResult res)
        {
            var chance = (deck.GetPvpWinChance(enemy) + deck.GetMmrWinChance(enemy)) / 2;
            var win = MinPvpCoinsForWin + (MaxPvpCoinsForWin - MinPvpCoinsForWin) * (1 - chance);
            return (long)Math.Round(res == FightResult.Win ? win : win / 2);
        }

        public static string CalculatePVPParams(this GameDeck d1, GameDeck d2, FightResult res, bool countsTowardDailyLimit = true)
        {
            if (countsTowardDailyLimit)
                ++d1.PVPDailyGamesPlayed;

            // before the MMR changes below
            var coins = d1.GetPVPCoinsFromDuel(d2, res);

            var chanceD1 = d1.GetMmrWinChance(d2);
            var chanceD2 = d2.GetMmrWinChance(d1);

            var sDif = d1.SeasonalPVPRank - d2.SeasonalPVPRank;
            var sChan = 1 / (1 + Math.Pow(10, -sDif / 400f));

            var gDif = d1.GlobalPVPRank - d2.GlobalPVPRank;
            var gChan = 1 / (1 + Math.Pow(10, -gDif / 400f));

            long gRank = 0;
            long sRank = 0;

            double mmrChange = 0;
            double mmreChange = 0;

            switch (res)
            {
                case FightResult.Win:
                    ++d1.PVPWinStreak;

                    var wsb = 20 * (1 + (d1.PVPWinStreak / 10));
                    if (wsb < 20) wsb = 20;
                    if (wsb > 40) wsb = 40;

                    sRank = (long)(80 * (1 - sChan)) + wsb;
                    gRank = (long)(40 * (1 - gChan)) + wsb;

                    mmrChange = MmrStep * (1 - chanceD1);
                    mmreChange = MmrStep * (0 - chanceD2);
                    break;

                case FightResult.Lose:
                    d1.PVPWinStreak = 0;
                    sRank = (long)(80 * (0 - sChan));
                    gRank = (long)(40 * (0 - gChan));

                    mmrChange = MmrStep * (0 - chanceD1);
                    mmreChange = MmrStep * (1 - chanceD2);
                    break;

                case FightResult.Draw:
                    sRank = (long)(40 * (1 - sChan));
                    gRank = (long)(20 * (1 - gChan));

                    // remis musi być zero-sum, inaczej rating obu graczy rośnie
                    mmrChange = MmrStep / 2 * (0.5 - chanceD1);
                    mmreChange = MmrStep / 2 * (0.5 - chanceD2);
                    break;
            }

            d1.MatachMakingRatio += mmrChange;
            d2.MatachMakingRatio += mmreChange;

            d1.GlobalPVPRank += gRank;
            d1.SeasonalPVPRank += sRank;
            // the opponent did not choose this duel, so its rank moves only half as much
            d2.GlobalPVPRank -= gRank / 2;
            d2.SeasonalPVPRank -= sRank / 2;

            if (d1.GlobalPVPRank < 0)
                d1.GlobalPVPRank = 0;

            if (d1.SeasonalPVPRank < 0)
                d1.SeasonalPVPRank = 0;

            if (d2.GlobalPVPRank < 0)
                d2.GlobalPVPRank = 0;

            if (d2.SeasonalPVPRank < 0)
                d2.SeasonalPVPRank = 0;

            d1.PVPCoins += coins;

            return $"**{coins:+0;-#}** PC **{gRank:+0;-#}** GR  **{sRank:+0;-#}** SR";
        }

        // the defender is not playing, so a won defence pays only a little and only up to a daily limit
        public const int DefenceWinCoins = 5;
        public const int DefenceCoinsPerDay = 50;

        // returns the PC paid, 0 once the daily limit is reached; the status counts the PC paid today
        public static long PayForWonDefence(this User defender, DateTime now)
        {
            var status = defender.TimeStatuses.FirstOrDefault(x => x.Type == StatusType.PvpDefence);
            if (status == null)
            {
                status = StatusType.PvpDefence.NewTimeStatus();
                defender.TimeStatuses.Add(status);
            }

            if (!status.IsActive(now))
            {
                status.IValue = 0;
                status.EndsAt = now.Date.AddDays(1);
            }

            var paid = Math.Max(0, Math.Min(DefenceWinCoins, DefenceCoinsPerDay - status.IValue));
            status.IValue += paid;
            defender.GameDeck.PVPCoins += paid;
            return paid;
        }

        public static void AddItem(this GameDeck deck, Item item)
        {
            var thisItem = deck.Items.FirstOrDefault(x => x.Type == item.Type && x.Quality == item.Quality);
            if (thisItem == null)
            {
                thisItem = item;
                deck.Items.Add(thisItem);
            }
            else thisItem.Count += item.Count;
        }

        public static bool RemoveItem(this GameDeck deck, Item item, int count = 1, bool check = true)
        {
            var thisItem = deck.Items.FirstOrDefault(x => x.Type == item.Type && x.Quality == item.Quality);
            if (thisItem != null)
            {
                var toRemove = item.Count * count;
                if (thisItem.Count < toRemove && check)
                    return false;

                thisItem.Count -= toRemove;

                if (thisItem.Count < 1)
                    deck.Items.Remove(thisItem);

                return true;
            }
            return false;
        }

        public static bool Pay(this User user, CurrencyCost cost, int count = 1)
        {
            var toPay = cost.Cost * count;
            switch (cost.Type)
            {
                case CurrencyType.TC:
                {
                    if (user.TcCnt >= toPay)
                    {
                        user.TcCnt -= toPay;
                        return true;
                    }
                    break;
                }

                case CurrencyType.AC:
                {
                    if (user.AcCnt >= toPay)
                    {
                        user.AcCnt -= toPay;
                        return true;
                    }
                    break;
                }

                case CurrencyType.SC:
                {
                    if (user.ScCnt >= toPay)
                    {
                        user.ScCnt -= toPay;
                        return true;
                    }
                    break;
                }

                case CurrencyType.PC:
                {
                    if (user.GameDeck.PVPCoins >= toPay)
                    {
                        user.GameDeck.PVPCoins -= toPay;
                        return true;
                    }
                    break;
                }

                case CurrencyType.CT:
                {
                    if (user.GameDeck.CTCnt >= toPay)
                    {
                        user.GameDeck.CTCnt -= toPay;
                        return true;
                    }
                    break;
                }

                default:
                    return false;
            }
            return false;
        }

        public static string GetAlterProfileUrl(this User user) => $"https://alter.sanakan.pl/user/{user.Shinden}/profile";

        public static double GetDeckPower(this GameDeck deck) => deck.DeckPower;

        public static bool NeedToSetDeckAgain(this GameDeck deck) => deck.DeckPower == -1;

        public static double CalculateDeckPower(this GameDeck deck)
            => CombineCardPowers(deck.Cards.Where(x => x.Active).Select(x => x.CalculateCardPower()));

        // in simulated deck fights a few strong cards beat more weaker ones of the same total power,
        // raising the powers to this exponent before adding them up evens that out
        public const double DeckPowerExponent = 1.025;

        public static double CombineCardPowers(IEnumerable<double> powers)
            => Math.Pow(powers.Sum(x => Math.Pow(x, DeckPowerExponent)), 1 / DeckPowerExponent);

        /// <summary>
        /// Przelicza zapisane w bazie pola talii (moc i liczba aktywnych kart) na podstawie kolekcji kart.
        /// Należy wołać po każdej operacji przenoszącej/zmieniającej własność lub aktywność kart.
        /// </summary>
        public static void RecalculateDeck(this GameDeck deck)
        {
            if (deck?.Cards == null)
                return;

            deck.CardsInDeck = deck.Cards.Count(x => x.Active);
            deck.DeckPower = deck.CalculateDeckPower();
        }

        public const int FreeCardCooldownHours = 22;
        public const int MaxFreeCardCooldownReductionHours = 12;

        public static int GetFreeCardCooldownReductionHours(this GameDeck deck)
        {
            var ultimateCards = deck.Cards.Where(x => x.FromFigure).ToList();
            var cnt = ultimateCards.Count;
            if (cnt > 5) cnt = 5;

            cnt += ultimateCards.Any(x => x.GetEffectiveQuality() > Quality.Alpha) ? 1 : 0;
            cnt += ultimateCards.Any(x => x.GetEffectiveQuality() > Quality.Gamma) ? 2 : 0;
            cnt += ultimateCards.Any(x => x.GetEffectiveQuality() > Quality.Zeta) ? 3 : 0;
            cnt += ultimateCards.Any(x => x.GetEffectiveQuality() > Quality.Lambda) ? 5 : 0;
            if (cnt > MaxFreeCardCooldownReductionHours) cnt = MaxFreeCardCooldownReductionHours;

            return cnt;
        }

        public static double GetMaxDeckPower(this GameDeck _) => MAX_DECK_POWER;

        public static double GetMinDeckPower(this GameDeck _) => MIN_DECK_POWER;

        public static int LimitOfCardsOnExpedition(this GameDeck _) => 10;

        public static string GetUserNameStatus(this GameDeck deck)
        {
            if (deck.Karma >= 30000) return $"Bugu";
            if (deck.Karma >= 10000) return $"Aniołeczek";
            if (deck.Karma >= 2000) return $"Papaj";
            if (deck.Karma >= 1600) return $"Miłościwy kumpel";
            if (deck.Karma >= 1200) return $"Oślepiony bugiem";
            if (deck.Karma >= 800) return $"Pan pokoiku";
            if (deck.Karma >= 400) return $"Błogosławiony rycerz";
            if (deck.Karma >= 200) return $"Pionek buga";
            if (deck.Karma >= 100) return $"Sługa buga";
            if (deck.Karma >= 50) return $"Biały koleś";
            if (deck.Karma >= 10) return $"Pantofel";
            if (deck.Karma >= 5) return $"Lizus";
            if (deck.Karma <= -30000) return $"Diabuł";
            if (deck.Karma <= -10000) return $"Diabołeczek";
            if (deck.Karma <= -2000) return $"Mroczny panocek";
            if (deck.Karma <= -1600) return $"Nienawistny koleżka";
            if (deck.Karma <= -1200) return $"Mściwy ślepiec";
            if (deck.Karma <= -800) return $"Pan wojenki";
            if (deck.Karma <= -400) return $"Przeklęty rycerz";
            if (deck.Karma <= -200) return $"Ciemny pionek";
            if (deck.Karma <= -100) return $"Sługa mroku";
            if (deck.Karma <= -50) return $"Murzynek";
            if (deck.Karma <= -10) return $"Rzezimieszek";
            if (deck.Karma <= -5) return $"Buntownik";
            return "Wieśniak";
        }

        public static Card GetWaifuCard(this GameDeck deck)
        {
            if (deck.PremiumWaifu != 0)
                return deck.Cards.FirstOrDefault(x => x.Id == deck.PremiumWaifu);

            return deck.Cards.Where(x => x.Character == deck.Waifu)
                .OrderBy(x => x.Rarity).ThenByDescending(x => x.Quality).FirstOrDefault();
        }

        public static IEnumerable<Tag> GetOrderedTags(this GameDeck deck) => deck.TagsOrder switch
        {
            TagsOrder.Alphabetically => deck.Tags.OrderBy(x => x.Name, System.StringComparer.Ordinal).ThenBy(x => x.Id),
            _ => deck.Tags.AsEnumerable()
        };

        public static List<Card> GetOrderedGalleryCardsUnlimited(this GameDeck deck, ulong galleryTagId)
        {
            return deck.Cards.Where(x => x.Tags.Any(t => t.Id == galleryTagId))
                .OrderBy(x => x.Rarity).ThenByDescending(x => x.Quality).ThenByDescending(x => x.BorderOverflow)
                .ThenBy(x => x.Character).ThenBy(x => x.BorderVariant).ThenBy(x => x.Id).ToList();
        }

        public static IEnumerable<Card> GetOrderedGalleryCards(this GameDeck deck, ulong galleryTagId)
            => deck.GetOrderedGalleryCardsUnlimited(galleryTagId).Take(deck.CardsInGallery);

        // the cards the profile shows in its gallery, in the order the player set
        public static IEnumerable<Card> GetProfileGalleryCards(this User user, ulong galleryTagId, int count)
        {
            if (user.Id == 1)
                return user.GameDeck.Cards.OrderBy(x => x.Rarity).Take(count);

            return user.GameDeck.GetGalleryCardsInDisplayOrder(galleryTagId).Take(count);
        }

        // the gallery within its limit: the cards the player ordered come first, the rest keep the default order
        public static List<Card> GetGalleryCardsInDisplayOrder(this GameDeck deck, ulong galleryTagId)
        {
            var cardsInGallery = deck.GetOrderedGalleryCards(galleryTagId).ToList();
            if (string.IsNullOrEmpty(deck.GalleryOrderedIds))
                return cardsInGallery;

            var ids = deck.GalleryOrderedIds.Split(" ")
                .Select(x => Api.Models.UserSiteProfile.TryParseIds(x)).Distinct();

            var cards = new List<Card>();
            foreach (var id in ids)
            {
                if (id == 0)
                    continue;

                var card = cardsInGallery.FirstOrDefault(x => x.Id == id);
                if (card != null)
                {
                    cards.Add(card);
                    cardsInGallery.Remove(card);
                }
            }

            cards.AddRange(cardsInGallery);
            return cards;
        }

        public static bool IsSupaBad(this GameDeck deck) => deck.Karma <= -5000;
        public static bool CanCreateDemon(this GameDeck deck) => deck.Karma <= -2000;

        public static bool IsSupaGood(this GameDeck deck) => deck.Karma >= 5000;
        public static bool CanCreateAngel(this GameDeck deck) => deck.Karma >= 2000;

        public static bool IsMarketDisabled(this GameDeck deck) => deck.Karma <= -400;

        public static bool IsBlackMarketDisabled(this GameDeck deck) => deck.Karma > -400;

        public static bool IsEvil(this GameDeck deck) => deck.Karma <= -200;

        public static bool IsGood(this GameDeck deck) => deck.Karma >= 200;

        public static bool IsNeutral(this GameDeck deck) => deck.Karma > -100 && deck.Karma < 100;

        public static double AffectionFromKarma(this GameDeck deck)
        {
            var karmaDif = deck.Karma / 150d;
            if (karmaDif < -6) karmaDif = -6;
            if (karmaDif > 6) karmaDif = 6;
            return karmaDif;
        }

        public static double GetStrongestCardPower(this GameDeck deck)
        {
            return deck.Cards.OrderByDescending(x => x.CardPower).FirstOrDefault()?.CardPower ?? 0;
        }

        public static List<ulong> GetTitlesWishList(this GameDeck deck)
        {
            return deck.Wishes.Where(x => x.Type == WishlistObjectType.Title).Select(x => x.ObjectId).ToList();
        }

        public static List<ulong> GetCardsWishList(this GameDeck deck)
        {
            return deck.Wishes.Where(x => x.Type == WishlistObjectType.Card).Select(x => x.ObjectId).ToList();
        }

        public static List<ulong> GetCharactersWishList(this GameDeck deck)
        {
            return deck.Wishes.Where(x => x.Type == WishlistObjectType.Character).Select(x => x.ObjectId).ToList();
        }

        public static bool AffectsWishlistCount(this WishlistObject obj) => obj.Type == WishlistObjectType.Character;

        public static bool RemoveCharacterFromWishList(this GameDeck deck, ulong id, Database.DatabaseContext db)
        {
            var en = deck.Wishes.FirstOrDefault(x => x.Type == WishlistObjectType.Character && x.ObjectId == id);
            if (en != null)
            {
                if (en.Entry == WishlistEntryType.Normal)
                {
                    if (!deck.WishlistIsPrivate)
                        db.CreateOrChangeWishlistCountBy(en.ObjectId, en.ObjectName, -1, -1);
                    deck.Wishes.Remove(en);
                }
                return true;
            }
            return false;
        }

        public static async Task<bool> RemoveCharacterFromWishListAsync(this GameDeck deck, ulong id, Database.DatabaseContext db)
        {
            var en = deck.Wishes.FirstOrDefault(x => x.Type == WishlistObjectType.Character && x.ObjectId == id);
            if (en != null)
            {
                if (en.Entry == WishlistEntryType.Normal)
                {
                    if (!deck.WishlistIsPrivate)
                        await db.WishlistCountData.CreateOrChangeWishlistCountByAsync(en.ObjectId, en.ObjectName, -1, -1);
                    deck.Wishes.Remove(en);
                }
                return true;
            }
            return false;
        }

        public static void RemoveFromWaifu(this GameDeck deck, Card card)
        {
            if (deck.PremiumWaifu == card.Id)
            {
                card.Affection -= 250;
                deck.PremiumWaifu = 0;
            }

            if (deck.Waifu == card.Character)
            {
                card.Affection -= 25;
                deck.Waifu = 0;
            }
        }

        public static bool RemoveCardFromWishList(this GameDeck deck, ulong id)
        {
            var en = deck.Wishes.FirstOrDefault(x => x.Type == WishlistObjectType.Card && x.ObjectId == id);
            if (en != null)
            {
                deck.Wishes.Remove(en);
                return true;
            }
            return false;
        }

        public static EmbedBuilder GetStatsView(this User u, IUser user)
        {
            return new EmbedBuilder
            {
                Color = EMType.Info.Color(),
                Title = $"Statystyki · {user.GetUserNickInGuild()}".TrimToLength(EmbedBuilder.MaxTitleLength),
            }
            .AddField("Aktywność", $"{u.MessagesCnt} wiadomości\n{u.CommandsCnt} poleceń", true)
            .AddStatsFields(u.Stats);
        }

        public static long GetRemainingExp(this User u)
        {
            var nextLvlExp = ExperienceManager.CalculateExpForLevel(u.Level + 1);
            var exp = nextLvlExp - u.ExpCnt;
            if (exp < 1) exp = 1;

            return exp;
        }

        public static string GetViewValueForTop(this User u, TopType type)
        {
            switch (type)
            {
                default:
                case TopType.Level:
                    return $"{u.Level} **LVL** ({u.ExpCnt} **EXP**)";

                case TopType.ScCnt:
                    return $"{u.ScCnt} **SC**";

                case TopType.TcCnt:
                    return $"{u.TcCnt} **TC**";

                case TopType.AcCnt:
                    return $"{u.AcCnt} **AC**";

                case TopType.PcCnt:
                    return $"{u.GameDeck.PVPCoins} **PC**";

                case TopType.Posts:
                    return $"{u.MessagesCnt}";

                case TopType.PostsMonthly:
                    return u.MessagesCnt > u.MessagesCntAtDate ? $"{u.MessagesCnt - u.MessagesCntAtDate}" : "0";

                case TopType.PostsMonthlyCharacter:
                    var monthlyMessages = u.MessagesCnt > u.MessagesCntAtDate ? u.MessagesCnt - u.MessagesCntAtDate : 0;
                    return monthlyMessages == 0 ? "0" : $"{u.CharacterCntFromDate / monthlyMessages}";

                case TopType.Commands:
                    return $"{u.CommandsCnt}";

                case TopType.Card:
                    return u.GameDeck.Cards.OrderByDescending(x => x.CardPower)?.FirstOrDefault()?.GetString(false, false, true) ?? "---";

                case TopType.Cards:
                    return $"{u.GameDeck.Cards.Count}";

                case TopType.CardsPower:
                    return u.GameDeck.GetCardCountStats();

                case TopType.Karma:
                case TopType.KarmaNegative:
                    return $"{u.GameDeck.Karma:F}";

                case TopType.Pvp:
                    return $"{u.GameDeck.GlobalPVPRank}";

                case TopType.PvpSeason:
                    return $"{u.GameDeck.SeasonalPVPRank}";
            }
        }

        public static string GetCardCountStats(this GameDeck deck)
            => FormatCardCountStats(deck.Cards.GroupBy(x => x.Rarity).ToDictionary(x => x.Key, x => x.Count()));

        public static string FormatCardCountStats(IReadOnlyDictionary<Rarity, int> counts)
        {
            string stats = "";

            foreach (Rarity rarity in (Rarity[])Enum.GetValues(typeof(Rarity)))
            {
                if (counts.TryGetValue(rarity, out var count) && count > 0)
                    stats += $"**{rarity.ToString().ToUpper()}**: {count} ";
            }

            return stats;
        }

        public static bool ApplySlotMachineSetting(this User user, SlotMachineSetting type, string value)
        {
            try
            {
                switch (type)
                {
                    case SlotMachineSetting.Beat:
                        var bt = (SlotMachineBeat)Enum.Parse(typeof(SlotMachineBeat), $"b{value}");
                        user.SMConfig.Beat = bt;
                        break;
                    case SlotMachineSetting.Rows:
                        var rw = (SlotMachineSelectedRows)Enum.Parse(typeof(SlotMachineSelectedRows), $"r{value}");
                        user.SMConfig.Rows = rw;
                        break;
                    case SlotMachineSetting.Multiplier:
                        var mt = (SlotMachineBeatMultiplier)Enum.Parse(typeof(SlotMachineBeatMultiplier), $"x{value}");
                        user.SMConfig.Multiplier = mt;
                        break;

                    default:
                        return false;
                }

                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static double StoreExpIfPossible(this User user, double exp)
        {
            var maxToTransfer = user.GameDeck.ExpContainer.GetMaxExpTransferToChest();
            if (maxToTransfer != -1)
            {
                exp = Math.Floor(exp);
                var diff = maxToTransfer - user.GameDeck.ExpContainer.ExpCount;
                if (diff <= exp) exp = Math.Floor(diff);
                if (exp < 0) exp = 0;
            }
            user.GameDeck.ExpContainer.ExpCount += exp;
            return exp;
        }

        public static Card GetCard(this User user, ulong id) => user.GameDeck.Cards.FirstOrDefault(x => x.Id == id);

        public static IEnumerable<Card> GetCards(this User user, ulong[] ids) => user.GameDeck.Cards.Where(x => ids.Any(c => c == x.Id));

        public static IEnumerable<Card> GetCardsByTag(this User user, ulong tagId) => user.GameDeck.Cards.Where(x => x.Tags.Any(c => c.Id == tagId));

        public static IEnumerable<Item> GetAllItems(this User user) => user.GameDeck.Items.OrderBy(x => x.Type).ThenBy(x => x.Quality);
    }
}
