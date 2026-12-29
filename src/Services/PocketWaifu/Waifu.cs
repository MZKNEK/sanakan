#pragma warning disable 1591

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services.PocketWaifu.Fight;
using Sanakan.Services.Time;
using AsyncKeyedLock;
using Sanakan.ShindenCompat;
using Sanakan.ShindenCompat.Models;
using System.Threading;
using Sanakan.Config;
using System.Net;

namespace Sanakan.Services.PocketWaifu
{
    public enum FightWinner
    {
        Card1, Card2, Draw
    }

    public enum HaremType
    {
        Rarity, Cage, Affection, Attack, Defence, Health, Tag, NoTag, Blocked, Broken, Picture, NoPicture, CustomPicture, Unique
    }

    public enum ShopType
    {
        Normal, Pvp, Activity
    }

    public enum CardImageType
    {
        Normal, Small, Profile
    }

    public enum ModifyTagActionType
    {
        Rename, Delete
    }

    public class Waifu
    {
        public const int FatigueFirstPhase = 550;
        public const int FatigueSecondPhase = 850;
        public const int FatigueThirdPhase = 1000;
        public const double FatigueRecoveryRate = 0.173;

        public const string AnimatedCardExtension = "webp";
        public const string NormalCardExtension = "webp";

        private const int DERE_TAB_SIZE = ((int)Dere.Yato) + 1;
        private DateTime _hiddeScalpelBeforeDate = new DateTime(2023, 5, 1);

        private static List<string> _qualityNamesList = Enum.GetNames(typeof(Quality)).ToList();

        private static Dictionary<string, Quality> _greekLetersAsQuality = new Dictionary<string, Quality>
        {
            { "alfa",       Quality.Alpha   },
            { "dzeta",      Quality.Zeta    },
            { "teta",       Quality.Theta   },
            { "iota",       Quality.Jota    },
            // { "my",         Quality.Mi      },
            // { "ny",         Quality.Ni      },
            // { "xi",         Quality.Ksi     },
            // { "ksy",        Quality.Ksi     },
            // { "ksey",       Quality.Ksi     },
            // { "omikron",    Quality.Omicron },
            // { "mikron",     Quality.Omicron },
            // { "pej",        Quality.Pi      },
            { "ipsilon",    Quality.Epsilon },
            { "ypsilon",    Quality.Epsilon },
            { "mega",       Quality.Omega   },
        };

        public static Dictionary<RecipeType, ItemRecipe> _recipes = new Dictionary<RecipeType, ItemRecipe>
        {
            { RecipeType.CrystalBall, new ItemRecipe(ItemType.CheckAffection.ToItem(),
                new List<Item>{ ItemType.CreationItemBase.ToItem(), ItemType.CardParamsReRoll.ToItem(), ItemType.DereReRoll.ToItem() },
                new List<CurrencyCost> { new CurrencyCost(5, CurrencyType.CT) })
            },
            { RecipeType.BloodyMarry, new ItemRecipe(ItemType.RemoveCurse.ToItem(),
                new List<Item>{ ItemType.CreationItemBase.ToItem(10), ItemType.BetterIncreaseUpgradeCnt.ToItem(5), ItemType.BloodOfYourWaifu.ToItem(5) })
            },
            { RecipeType.YourBlood, new ItemRecipe(ItemType.BetterIncreaseUpgradeCnt.ToItem(),
                new List<Item>{ ItemType.CreationItemBase.ToItem(), ItemType.BloodOfYourWaifu.ToItem(2) })
            },
            { RecipeType.WaifuBlood, new ItemRecipe(ItemType.BloodOfYourWaifu.ToItem(),
                new List<Item>{ ItemType.CreationItemBase.ToItem(), ItemType.BetterIncreaseUpgradeCnt.ToItem(2) })
            },
            { RecipeType.DereChange, new ItemRecipe(ItemType.DereReRoll.ToItem(5),
                new List<Item>{ ItemType.CreationItemBase.ToItem(), ItemType.CardParamsReRoll.ToItem(5) })
            },
            { RecipeType.StatsChange, new ItemRecipe(ItemType.CardParamsReRoll.ToItem(5),
                new List<Item>{ ItemType.CreationItemBase.ToItem(), ItemType.DereReRoll.ToItem(5) })
            },
            { RecipeType.CheckCurse, new ItemRecipe(ItemType.CheckCurse.ToItem(),
                new List<Item>{ ItemType.CreationItemBase.ToItem(), ItemType.CheckAffection.ToItem() })
            }
        };

        private static readonly AsyncKeyedLocker<ulong> _cardGenLocker = new AsyncKeyedLocker<ulong>(x =>
        {
            x.PoolSize = 100;
            x.PoolInitialFill = 5;
            x.MaxCount = 1;
        });

        private static string[] _imgExtWithAlpha = { "png", "webp", "gif" };

        // the limits a picture set on a card must fit, told to the player when saving it fails
        internal static string CardImageSaveError(Card card, bool animated)
        {
            var limits = $"Plik może ważyć najwyżej {ImageProcessing.MaxImageBytes / (1024 * 1024)} MB, mieć do {ImageProcessing.MaxImageDimension} px na bok i format png, jpg, gif lub webp.";
            if (!animated)
                return $"Nie udało się zapisać obrazka! {limits}";

            var size = ImageProcessing.CardImageSize(card);
            var frames = ImageProcessing.FramesWithinBudget(size.Width, size.Height, int.MaxValue);
            return $"Nie udało się zapisać obrazka! {limits} Animacja może mieć łącznie do {ImageProcessing.MaxImagePixels / 1_000_000} mln pikseli"
                + $" (szerokość × wysokość × liczba klatek), czyli przy {size.Width}×{size.Height} około {frames} klatek.";
        }

        private static readonly List<ItemType> _ultMarketItems = new List<(ItemType, int)>
        {
            (ItemType.FigureBodyPart,       1),
            (ItemType.FigureClothesPart,    1),
            (ItemType.FigureHeadPart,       1),
            (ItemType.FigureLeftArmPart,    1),
            (ItemType.FigureLeftLegPart,    1),
            (ItemType.FigureRightArmPart,   1),
            (ItemType.FigureRightLegPart,   1),
        }.ToRealList();

        private static readonly Dictionary<Quality, List<Quality>> _ultMarket = new Dictionary<Quality, List<Quality>>
        {
            {Quality.Alpha, new List<(Quality, int)>
                {
                    (Quality.Alpha,   85),
                    (Quality.Beta,    9),
                    (Quality.Gamma,   6),


                }.ToRealList()
            },
            {Quality.Beta, new List<(Quality, int)>
                {
                    (Quality.Alpha,   40),
                    (Quality.Beta,    45),
                    (Quality.Gamma,   9),
                    (Quality.Delta,   6),


                }.ToRealList()
            },
            {Quality.Gamma, new List<(Quality, int)>
                {
                    (Quality.Alpha,   22),
                    (Quality.Beta,    28),
                    (Quality.Gamma,   35),
                    (Quality.Delta,   9),
                    (Quality.Epsilon, 6),


                }.ToRealList()
            },
            {Quality.Delta, new List<(Quality, int)>
                {
                    (Quality.Alpha,   15),
                    (Quality.Beta,    18),
                    (Quality.Gamma,   22),
                    (Quality.Delta,   30),
                    (Quality.Epsilon, 9),
                    (Quality.Zeta,    6),


                }.ToRealList()
            },
            {Quality.Epsilon, new List<(Quality, int)>
                {
                    (Quality.Alpha,   11),
                    (Quality.Beta,    13),
                    (Quality.Gamma,   14),
                    (Quality.Delta,   20),
                    (Quality.Epsilon, 27),
                    (Quality.Zeta,    9),
                    (Quality.Eta,     6),


                }.ToRealList()
            },
            {Quality.Zeta, new List<(Quality, int)>
                {
                    (Quality.Alpha,   9),
                    (Quality.Beta,    10),
                    (Quality.Gamma,   12),
                    (Quality.Delta,   13),
                    (Quality.Epsilon, 19),
                    (Quality.Zeta,    24),
                    (Quality.Eta,     8),
                    (Quality.Theta,   5),
                }.ToRealList()
            },
            {Quality.Eta, new List<(Quality, int)>
                {
                    (Quality.Alpha,   7),
                    (Quality.Beta,    9),
                    (Quality.Gamma,   10),
                    (Quality.Delta,   12),
                    (Quality.Epsilon, 13),
                    (Quality.Zeta,    17),
                    (Quality.Eta,     21),
                    (Quality.Theta,   7),
                    (Quality.Jota,    4),
                }.ToRealList()
            },
            {Quality.Theta, new List<(Quality, int)>
                {
                    (Quality.Alpha,   6),
                    (Quality.Beta,    7),
                    (Quality.Gamma,   8),
                    (Quality.Delta,   10),
                    (Quality.Epsilon, 11),
                    (Quality.Zeta,    13),
                    (Quality.Eta,     16),
                    (Quality.Theta,   18),
                    (Quality.Jota,    7),
                    (Quality.Lambda,  4),
                }.ToRealList()
            },
            {Quality.Jota, new List<(Quality, int)>
                {
                    (Quality.Alpha,   5),
                    (Quality.Beta,    6),
                    (Quality.Gamma,   7),
                    (Quality.Delta,   9),
                    (Quality.Epsilon, 10),
                    (Quality.Zeta,    12),
                    (Quality.Eta,     13),
                    (Quality.Theta,   14),
                    (Quality.Jota,    15),
                    (Quality.Lambda,  6),
                    (Quality.Sigma,   3),
                }.ToRealList()
            },
            {Quality.Lambda, new List<(Quality, int)>
                {
                    (Quality.Alpha,   5),
                    (Quality.Beta,    6),
                    (Quality.Gamma,   7),
                    (Quality.Delta,   8),
                    (Quality.Epsilon, 9),
                    (Quality.Zeta,    10),
                    (Quality.Eta,     11),
                    (Quality.Theta,   12),
                    (Quality.Jota,    13),
                    (Quality.Lambda,  12),
                    (Quality.Sigma,   6),
                    (Quality.Omega,   1),
                }.ToRealList()
            },
            {Quality.Sigma, new List<(Quality, int)>
                {
                    (Quality.Alpha,   3),
                    (Quality.Beta,    4),
                    (Quality.Gamma,   5),
                    (Quality.Delta,   7),
                    (Quality.Epsilon, 8),
                    (Quality.Zeta,    9),
                    (Quality.Eta,     11),
                    (Quality.Theta,   13),
                    (Quality.Jota,    14),
                    (Quality.Lambda,  15),
                    (Quality.Sigma,   10),
                    (Quality.Omega,   1),
                }.ToRealList()
            },
            {Quality.Omega, new List<(Quality, int)>
                {
                    (Quality.Alpha,   3),
                    (Quality.Beta,    4),
                    (Quality.Gamma,   5),
                    (Quality.Delta,   7),
                    (Quality.Epsilon, 8),
                    (Quality.Zeta,    9),
                    (Quality.Eta,     10),
                    (Quality.Theta,   11),
                    (Quality.Jota,    12),
                    (Quality.Lambda,  13),
                    (Quality.Sigma,   15),
                    (Quality.Omega,   3),
                }.ToRealList()
            }
        };

        private static List<Dere> _dereToRandomize = new List<Dere>
        {
            Dere.Tsundere,
            Dere.Kamidere,
            Dere.Deredere,
            Dere.Yandere,
            Dere.Dandere,
            Dere.Kuudere,
            Dere.Mayadere,
            Dere.Bodere
        };

        private static double[,] _dereDmgRelation = new double[DERE_TAB_SIZE, DERE_TAB_SIZE]
        {
            // Yato is a fusion of Yami and Raito: against normal characters it leans to the stronger parent,
            // to both parents it is the same x1.5 both ways, and against itself x0.5 like each parent
            //Tsundere, Kamidere, Deredere, Yandere, Dandere, Kuudere, Mayadere, Bodere, Yami, Raito, Yato
            { 0.5,      2,        2,        2,       2,       2,       2,        2,      3,    3,     3     }, //Tsundere
            { 1,        0.5,      2,        0.5,     1,       1,       1,        1,      2,    1,     1.75  }, //Kamidere
            { 1,        1,        0.5,      2,       0.5,     1,       1,        1,      2,    1,     1.75  }, //Deredere
            { 1,        1,        1,        0.5,     2,       0.5,     1,        1,      2,    1,     1.75  }, //Yandere
            { 1,        1,        1,        1,       0.5,     2,       0.5,      1,      2,    1,     1.75  }, //Dandere
            { 1,        1,        1,        1,       1,       0.5,     2,        0.5,    2,    1,     1.75  }, //Kuudere
            { 1,        0.5,      1,        1,       1,       1,       0.5,      2,      2,    1,     1.75  }, //Mayadere
            { 1,        2,        0.5,      1,       1,       1,       1,        0.5,    2,    1,     1.75  }, //Bodere
            { 1,        1,        1,        1,       1,       1,       1,        1,      0.5,  3,     1.5   }, //Yami
            { 0.5,      0.5,      0.5,      0.5,     0.5,     0.5,     0.5,      0.5,    3,    0.5,   1.5   }, //Raito
            { 0.5,      0.6,      0.6,      0.6,     0.6,     0.6,     0.6,      0.6,    1.5,  1.5,   0.5   }, //Yato
        };

        private Timer _timer;
        private Events _events;
        private Helper _helper;
        private ILogger _logger;
        private IConfig _config;
        private TagHelper _tags;
        private Shinden _shinden;
        private ISystemTime _time;
        private ImageProcessing _img;
        private Expedition _expedition;
        private ShindenClient _shClient;
        private DiscordSocketClient _client;

        public Waifu(ImageProcessing img, ShindenClient client, Events events, ILogger logger, Expedition expedition,
            DiscordSocketClient discord, Helper helper, ISystemTime time, Shinden shinden, TagHelper tags, IConfig config)
        {
            _img = img;
            _time = time;
            _tags = tags;
            _config = config;
            _events = events;
            _logger = logger;
            _helper = helper;
            _client = discord;
            _shinden = shinden;
            _shClient = client;
            _expedition = expedition;

            _timer = new Timer(_ =>
            {
                try
                {
                    if (_config.Get().AutoCleanCards)
                    {
                        _ = CleanCards(5);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError($"Waifu: clean cards: {ex}");
                }
            },
            null,
            TimeSpan.FromDays(1),
            TimeSpan.FromDays(5));
        }

        public CardCollectionInfo GetCardsDetails(IEnumerable<Card> cards)
        {
            int prevRestarts = 0;
            int prevCardKC = 0;
            int prevCardActiveKC = 0;
            double prevPower = 0;
            var collectionInfo = new CardCollectionInfo();
            foreach (var card in cards)
            {
                collectionInfo.TotalCardsCount++;
                collectionInfo.RestartCount += card.RestartCnt;
                collectionInfo.OverflowCount += card.BorderOverflow;
                collectionInfo.TotalKCount += card.WhoWantsCount;
                collectionInfo.TotalActiveKCCount += card.AWhoWantsCount;

                if (card.Unique)
                {
                    collectionInfo.UniqueCardsCount++;
                }

                string rqKey = string.Empty;
                if (card.FromFigure)
                {
                    collectionInfo.UltimateCardsCount++;
                    collectionInfo.TotalUltimateCardPower += card.CardPower;
                    if (card.BorderOverflow > 0)
                    {
                        rqKey = card.Quality.ToString() + $"+{card.BorderOverflow}";
                    }
                    else
                    {
                        rqKey = card.Quality.ToString();
                    }
                }
                else
                {
                    collectionInfo.TotalNormalCardPower += card.CardPower;
                    rqKey = card.Rarity.ToString();
                }

                if (!string.IsNullOrEmpty(card.CustomImage))
                {
                    if (card.IsAnimatedImage)
                    {
                        collectionInfo.CameraCount++;
                    }
                    else
                    {
                        collectionInfo.ScalpelCount++;
                    }
                }

                if (!string.IsNullOrEmpty(card.CustomBorder))
                {
                    collectionInfo.ScissorsCount++;
                }

                if (card.Expedition != CardExpedition.None)
                {
                    collectionInfo.CardsOnExpeditions.Add(card);
                }

                if (prevRestarts < card.RestartCnt)
                {
                    prevRestarts = card.RestartCnt;
                    collectionInfo.CardWithMostRestarts = card;
                }

                if (prevPower < card.CardPower)
                {
                    prevPower = card.CardPower;
                    collectionInfo.MostPowerfulCard = card;
                }

                if (prevCardKC < card.WhoWantsCount)
                {
                    prevCardKC = card.WhoWantsCount;
                    collectionInfo.CardWithMostKC = card;
                }

                if (prevCardActiveKC < card.AWhoWantsCount)
                {
                    prevCardActiveKC = card.AWhoWantsCount;
                    collectionInfo.CardWithMostActiveKC = card;
                }

                if (!collectionInfo.CardsByRarityAndQuality.TryAdd(rqKey, 1))
                {
                    collectionInfo.CardsByRarityAndQuality[rqKey]++;
                }
            }

            return collectionInfo;
        }

        static public double GetDereDmgMultiplier(Card atk, Card def) => GetDereDmgMultiplier(atk.Dere, def.Dere);

        static public double GetDereDmgMultiplier(Dere atk, Dere def)
        {
            var multiplier = _dereDmgRelation[(int)def, (int)atk];
            if (def == Dere.Kamidere) multiplier = Math.Min(multiplier, 1);
            if (atk == Dere.Mayadere) multiplier = Math.Max(multiplier, 1);
            return multiplier;
        }

        public ItemRecipe GetItemRecipe(RecipeType type) => _recipes[type];

        public string GetItemRecipesList() => $"**Przepisy**:\n\n{string.Join("\n", _recipes.Select((x, i) => $"**[{i+1}]** {x.Value.Name}"))}";

        public List<string> CleanCards(int cardsOldInDays)
        {
            var deletedImages = new List<string>();
            var dateToCheck = _time.Now().AddDays(-cardsOldInDays);
            foreach (var filePath in Directory.GetFiles(Dir.Cards))
            {
                try
                {
                    var isInvalidPath = Path.GetExtension(filePath) switch
                    {
                        ".png" => false,
                        ".PNG" => false,
                        ".webp" => false,
                        ".WEBP" => false,
                        _ => true
                    };

                    if (isInvalidPath)
                        continue;

                    var createdAt = File.GetCreationTime(filePath);
                    if (createdAt < dateToCheck)
                    {
                        var fileName = Path.GetFileName(filePath);
                        var profileFilePath = $"{Dir.CardsInProfiles}/{fileName}";

                        File.Delete(filePath);
                        deletedImages.Add(filePath);
                        File.Delete(profileFilePath);
                        deletedImages.Add(profileFilePath);

                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError($"Waifu: clean cards: {filePath}: {ex.Message}");
                }
            }
            return deletedImages;
        }

        public List<Card> GetListInRightOrder(IEnumerable<Card> list, HaremType type, string tag)
        {
            switch (type)
            {
                case HaremType.Health:
                    return list.OrderByDescending(x => x.GetHealthWithPenalty()).ToList();

                case HaremType.Affection:
                    return list.OrderByDescending(x => x.Affection).ToList();

                case HaremType.Attack:
                    return list.OrderByDescending(x => x.GetAttackWithBonus()).ToList();

                case HaremType.Defence:
                    return list.OrderByDescending(x => x.GetDefenceWithBonus()).ToList();

                case HaremType.Unique:
                    return list.Where(x => x.Unique).ToList();

                case HaremType.Cage:
                    return list.Where(x => x.InCage).ToList();

                case HaremType.Blocked:
                    return list.Where(x => !x.IsTradable).ToList();

                case HaremType.Broken:
                    return list.Where(x => x.IsBroken()).ToList();

                case HaremType.Tag:
                    {
                        var nList = list.ToList();
                        var tagList = tag.Split("|").First().Split(" ").ToList();
                        foreach (var t in tagList)
                        {
                            if (t.Length < 1)
                                continue;

                            nList = nList.Where(x => x.Tags.Any(c => c.Name.Equals(t, StringComparison.CurrentCultureIgnoreCase))).ToList();
                        }
                        return nList;
                    }

                case HaremType.NoTag:
                    {
                        var nList = list.ToList();
                        var tagList = tag.Split("|").First().Split(" ").ToList();
                        foreach (var t in tagList)
                        {
                            if (t.Length < 1)
                                continue;

                            nList = nList.Where(x => !x.Tags.Any(c => c.Name.Equals(t, StringComparison.CurrentCultureIgnoreCase))).ToList();
                        }
                        return nList;
                    }

                case HaremType.Picture:
                    return list.Where(x => x.HasImage()).ToList();

                case HaremType.NoPicture:
                    return list.Where(x => x.Image == null).ToList();

                case HaremType.CustomPicture:
                    return list.Where(x => x.CustomImage != null).ToList();

                default:
                case HaremType.Rarity:
                    return list.OrderBy(x => x.Rarity).ToList();
            }
        }

        static public Rarity RandomizeRarity()
        {
            var num = Fun.GetRandomValue(1000);
            if (num < 5) return Rarity.SS;
            if (num < 25) return Rarity.S;
            if (num < 75) return Rarity.A;
            if (num < 175) return Rarity.B;
            if (num < 370) return Rarity.C;
            if (num < 620) return Rarity.D;
            return Rarity.E;
        }

        public static readonly Rarity[] DrawableRarities = { Rarity.SS, Rarity.S, Rarity.A, Rarity.B, Rarity.C, Rarity.D, Rarity.E };

        public Rarity RandomizeRarity(List<Rarity> rarityExcluded)
        {
            if (rarityExcluded == null) return RandomizeRarity();
            if (rarityExcluded.Count < 1) return RandomizeRarity();

            var list = new List<RarityChance>()
            {
                new RarityChance(5,    Rarity.SS),
                new RarityChance(25,   Rarity.S ),
                new RarityChance(75,   Rarity.A ),
                new RarityChance(175,  Rarity.B ),
                new RarityChance(370,  Rarity.C ),
                new RarityChance(620,  Rarity.D ),
                new RarityChance(1000, Rarity.E ),
            };

            var ex = list.Where(x => rarityExcluded.Any(c => c == x.Rarity)).ToList();
            foreach (var e in ex) list.Remove(e);

            // packs saved before the api rejected this would otherwise never open
            if (list.Count == 0) return RandomizeRarity();

            var num = Fun.GetRandomValue(1000);
            foreach (var rar in list)
            {
                if (num < rar.Chance)
                    return rar.Rarity;
            }
            return list.Last().Rarity;
        }

        public ItemType RandomizeItemFromBlackMarket()
        {
            var num = Fun.GetRandomValue(1000);
            if (num < 2) return ItemType.IncreaseExpSmall;
            if (num < 8) return ItemType.BetterIncreaseUpgradeCnt;
            if (num < 22) return ItemType.IncreaseUpgradeCnt;
            if (num < 70) return ItemType.AffectionRecoveryGreat;
            if (num < 120) return ItemType.AffectionRecoveryBig;
            if (num < 180) return ItemType.CardParamsReRoll;
            if (num < 250) return ItemType.DereReRoll;
            if (num < 780) return ItemType.AffectionRecoveryNormal;
            return ItemType.AffectionRecoverySmall;
        }

        public Item RandomizeItemFromMarketUlt(Card card)
        {
            var cardQuality = card.GetEffectiveQuality();
            var itemType = Fun.GetOneRandomFrom(_ultMarketItems);
            var itemQuality = Fun.GetOneRandomFrom(_ultMarket[cardQuality]);
            return itemType.ToItem(1, itemQuality);
        }

        public ItemType RandomizeItemFromMarket()
        {
            var num = Fun.GetRandomValue(1000);
            if (num < 2) return ItemType.IncreaseExpSmall;
            if (num < 15) return ItemType.IncreaseUpgradeCnt;
            if (num < 80) return ItemType.AffectionRecoveryBig;
            if (num < 145) return ItemType.CardParamsReRoll;
            if (num < 230) return ItemType.DereReRoll;
            if (num < 480) return ItemType.AffectionRecoveryNormal;
            return ItemType.AffectionRecoverySmall;
        }

        public ItemWithCost[] GetItemsWithCost()
        {
            return new ItemWithCost[]
            {
                new ItemWithCost(3,     ItemType.AffectionRecoverySmall.ToItem()),
                new ItemWithCost(14,    ItemType.AffectionRecoveryNormal.ToItem()),
                new ItemWithCost(109,   ItemType.AffectionRecoveryBig.ToItem()),
                new ItemWithCost(29,    ItemType.DereReRoll.ToItem()),
                new ItemWithCost(79,    ItemType.CardParamsReRoll.ToItem()),
                new ItemWithCost(1099,  ItemType.IncreaseUpgradeCnt.ToItem()),
                new ItemWithCost(69,    ItemType.ChangeCardImage.ToItem()),
                new ItemWithCost(999,   ItemType.SetCustomImage.ToItem()),
                new ItemWithCost(659,   ItemType.SetCustomBorder.ToItem()),
                new ItemWithCost(149,   ItemType.ChangeStarType.ToItem()),
                new ItemWithCost(104,   ItemType.RandomBoosterPackSingleE.ToItem()),
                new ItemWithCost(989,   ItemType.BigRandomBoosterPackE.ToItem()),
                new ItemWithCost(1409,  ItemType.RandomTitleBoosterPackSingleE.ToItem()),
                new ItemWithCost(404,   ItemType.SeasonBoosterPack.ToItem()),
                new ItemWithCost(369,   ItemType.ResetCardValue.ToItem()),
                new ItemWithCost(4999,  ItemType.SetCustomAnimatedImage.ToItem()),
                new ItemWithCost(444,   ItemType.GiveTagSlot.ToItem()),
                new ItemWithCost(99999, ItemType.NotAnItem.ToItem()),
                new ItemWithCost(55,    ItemType.ChangeBorderVariant.ToItem()),
                new ItemWithCost(99,    ItemType.IncreasePrecision.ToItem()),
            };
        }

        public ItemWithCost[] GetItemsWithCostForPVP()
        {
            return new ItemWithCost[]
            {
                new ItemWithCost(69,    ItemType.AffectionRecoveryNormal.ToItem()),
                new ItemWithCost(699,   ItemType.IncreaseExpBig.ToItem()),
                new ItemWithCost(1699,  ItemType.CheckAffection.ToItem()),
                new ItemWithCost(3999,  ItemType.IncreaseUpgradeCnt.ToItem()),
                new ItemWithCost(11999, ItemType.BetterIncreaseUpgradeCnt.ToItem()),
                new ItemWithCost(1699,  ItemType.ChangeCardImage.ToItem()),
                new ItemWithCost(32999, ItemType.SetCustomImage.ToItem()),
                new ItemWithCost(4999,  ItemType.IncreaseUltimateAllBig.ToItem()),
                new ItemWithCost(1469,  ItemType.CreationItemBase.ToItem()),
                new ItemWithCost(11999, ItemType.BloodOfYourWaifu.ToItem()),
                new ItemWithCost(1599,  ItemType.ChangeStarType.ToItem()),
                new ItemWithCost(4099,  ItemType.RandomBoosterPackSingleE.ToItem()),
                new ItemWithCost(999,   ItemType.IncreasePrecision.ToItem()),
            };
        }

        public ItemWithCost[] GetItemsWithCostForActivityShop()
        {
            return new ItemWithCost[]
            {
                new ItemWithCost(6,     ItemType.AffectionRecoveryBig.ToItem()),
                new ItemWithCost(18,    ItemType.IncreaseExpBig.ToItem()),
                new ItemWithCost(99,    ItemType.IncreaseUpgradeCnt.ToItem()),
                new ItemWithCost(345,   ItemType.SetCustomImage.ToItem()),
                new ItemWithCost(99,    ItemType.RandomBoosterPackSingleE.ToItem()),
                new ItemWithCost(939,   ItemType.BigRandomBoosterPackE.ToItem()),
                new ItemWithCost(37,    ItemType.CreationItemBase.ToItem()),
                new ItemWithCost(172,   ItemType.SetCustomBorder.ToItem()),
                new ItemWithCost(49,    ItemType.ChangeBorderVariant.ToItem()),
            };
        }

        public ItemWithCost[] GetItemsWithCostForShop(ShopType type)
        {
            switch (type)
            {
                case ShopType.Activity:
                    return GetItemsWithCostForActivityShop();

                case ShopType.Pvp:
                    return GetItemsWithCostForPVP();

                case ShopType.Normal:
                default:
                    return GetItemsWithCost();
            }
        }

        public CardSource GetBoosterpackSource(ShopType type)
        {
            switch (type)
            {
                case ShopType.Activity:
                    return CardSource.ActivityShop;

                case ShopType.Pvp:
                    return CardSource.PvpShop;

                default:
                case ShopType.Normal:
                    return CardSource.Shop;
            }
        }

        public string GetShopItemLabel(ShopType type, int number, ItemWithCost item) => $"{GetShopName(type)}:{number}:{item.Item.Name}";

        public string GetShopName(ShopType type)
        {
            switch (type)
            {
                case ShopType.Activity:
                    return "Kiosk";

                case ShopType.Pvp:
                    return "Koszary";

                case ShopType.Normal:
                default:
                    return "Sklepik";
            }
        }

        public string GetShopCurrencyName(ShopType type)
        {
            switch (type)
            {
                case ShopType.Activity:
                    return "AC";

                case ShopType.Pvp:
                    return "PC";

                case ShopType.Normal:
                default:
                    return "TC";
            }
        }

        public void IncreaseMoneySpentOnCookies(ShopType type, User user, long cost)
        {
            switch (type)
            {
                case ShopType.Normal:
                    user.Stats.WastedTcOnCookies += cost;
                    break;

                case ShopType.Pvp:
                    user.Stats.WastedPuzzlesOnCookies += cost;
                    break;

                case ShopType.Activity:
                    user.Stats.WastedActivityOnCookies += cost;
                    break;

                default:
                    break;
            }
        }

        public void IncreaseMoneySpentOnCards(ShopType type, User user, long cost)
        {
            switch (type)
            {
                case ShopType.Normal:
                    user.Stats.WastedTcOnCards += cost;
                    break;

                case ShopType.Pvp:
                    user.Stats.WastedPuzzlesOnCardsReal += cost;
                    break;

                case ShopType.Activity:
                    user.Stats.WastedActivityOnCards += cost;
                    break;

                default:
                    break;
            }
        }

        public void RemoveMoneyFromUser(ShopType type, User user, long cost)
        {
            switch (type)
            {
                case ShopType.Normal:
                    user.TcCnt -= cost;
                    break;

                case ShopType.Pvp:
                    user.GameDeck.PVPCoins -= cost;
                    break;

                case ShopType.Activity:
                    user.AcCnt -= cost;
                    break;

                default:
                    break;
            }
        }

        public static long GetShopCost(int itemCount, int unitCost) => (long)itemCount * unitCost;

        public const int MinCharactersInTitlePack = 4;
        private const int TitlePackMidCharacters = 8;
        private const int TitlePackFullCharacters = 16;
        private const int TitlePackMaxCost = 10000;
        private const int TitlePackMidCost = 2000;

        // falls linearly from 10000 at 4 characters to 2000 at 8 and to the shop price at 16
        public static int GetTitlePackCost(int characters, int shopCost)
        {
            if (characters >= TitlePackFullCharacters)
                return shopCost;

            if (characters >= TitlePackMidCharacters)
                return (int)Math.Round(TitlePackMidCost - (TitlePackMidCost - shopCost) * (characters - TitlePackMidCharacters)
                    / (double)(TitlePackFullCharacters - TitlePackMidCharacters), MidpointRounding.AwayFromZero);

            return TitlePackMaxCost - (TitlePackMaxCost - TitlePackMidCost) * (characters - MinCharactersInTitlePack)
                / (TitlePackMidCharacters - MinCharactersInTitlePack);
        }

        public bool CheckIfUserCanBuy(ShopType type, User user, long cost)
        {
            switch (type)
            {
                case ShopType.Normal:
                    return user.TcCnt >= cost;

                case ShopType.Pvp:
                    return user.GameDeck.PVPCoins >= cost;

                case ShopType.Activity:
                    return user.AcCnt >= cost;

                default:
                    return false;
            }
        }

        public class ShopPurchase
        {
            public ShopType Type { get; init; }
            public ItemWithCost Item { get; init; }
            public int Number { get; init; }
            public int Count { get; init; }
            public long Cost { get; init; }
            public bool CustomCost { get; init; }
            public int Characters { get; init; }
            public ulong TitleId { get; init; }
            public string PackName { get; init; } = "";
            public string Season { get; init; }

            public bool NeedsConfirmation => Item.Item.Type == ItemType.RandomTitleBoosterPackSingleE;
        }

        public async Task<Embed> ExecuteShopAsync(ShopType type, Config.IConfig config, IUser discordUser, int selectedItem, string specialCmd)
        {
            var (reply, purchase) = await PrepareShopPurchaseAsync(type, discordUser, selectedItem, specialCmd);
            return reply ?? await CompleteShopPurchaseAsync(config, discordUser, purchase);
        }

        // either a reply (shop view, item info or an error) or a purchase that is not paid yet
        public async Task<(Embed Reply, ShopPurchase Purchase)> PrepareShopPurchaseAsync(ShopType type, IUser discordUser, int selectedItem, string specialCmd)
        {
            static (Embed, ShopPurchase) Reply(Embed embed) => (embed, null);
            static (Embed, ShopPurchase) Error(string text) => (text.ToEmbedMessage(EMType.Error).Build(), null);

            var itemsToBuy = GetItemsWithCostForShop(type);
            if (selectedItem <= 0)
            {
                return Reply(GetShopView(itemsToBuy, GetShopName(type), GetShopCurrencyName(type)));
            }

            if (selectedItem > itemsToBuy.Length)
            {
                return Error($"{discordUser.Mention} nie odnaleziono takiego przedmiotu do zakupu.");
            }

            var thisItem = itemsToBuy[selectedItem - 1];
            if (specialCmd == "info")
            {
                return Reply(GetItemShopInfo(thisItem));
            }

            bool multipleParams = false;
            int itemCount = 0;
            int titleId = 0;

            if (specialCmd.Contains(":"))
            {
                multipleParams = true;
                var moreNumbers = specialCmd.Split(":");
                if (moreNumbers.Length > 1)
                {
                    if (!int.TryParse(moreNumbers[1], out itemCount))
                    {
                        return Error($"{discordUser.Mention} liczbę poproszę, a nie jakieś bohomazy.");
                    }

                    if (!int.TryParse(moreNumbers[0], out titleId))
                    {
                        return Error($"{discordUser.Mention} liczbę poproszę, a nie jakieś bohomazy.");
                    }
                }
            }
            else
            {
                if (!int.TryParse(specialCmd, out itemCount))
                {
                    return Error($"{discordUser.Mention} liczbę poproszę, a nie jakieś bohomazy.");
                }
                titleId = itemCount;
            }

            if (itemCount < 1)
                itemCount = 1;

            bool isWrongType = false;
            ulong boosterPackTitleId = 0;
            string boosterPackTitleName = "";
            string boosterPackSeason = null;
            int unitCost = thisItem.Cost;
            int charactersInTitle = 0;
            switch (thisItem.Item.Type)
            {
                case ItemType.RandomTitleBoosterPackSingleE:
                    if (titleId < 1)
                    {
                        return Error($"{discordUser.Mention} niepoprawne id serii.");
                    }

                    if (!multipleParams)
                        itemCount = 1;

                    var titleInfo = await _shinden.GetInfoFromTitleAsync((ulong)titleId);
                    if (titleInfo == null)
                    {
                        return Error($"{discordUser.Mention} nie odnaleziono tytułu o podanym id.");
                    }
                    if (titleInfo.TagCategories.Any(x => x.Tags.Any(x => x.Name.Equals("Reklama", StringComparison.InvariantCultureIgnoreCase))))
                    {
                        return Error($"{discordUser.Mention} tytuł jest reklamą.");
                    }
                    if (titleInfo is IAnimeTitleInfo ati)
                    {
                        isWrongType = ati.Type switch
                        {
                            AnimeType.NotSpecified  => true,
                            AnimeType.Music         => true,
                            _ => false
                        };
                    }
                    if (isWrongType)
                    {
                        return Error($"{discordUser.Mention} tytuł posiada niepoprawny typ.");
                    }
                    var charsInTitle = await _shinden.GetCharactersFromTitleAsync(titleInfo.Id);
                    if (charsInTitle == null || charsInTitle.Count < 1)
                    {
                        return Error($"{discordUser.Mention} nie odnaleziono postaci pod podanym tytułem.");
                    }
                    // rows without a character (e.g. staff only) come with id 0
                    charactersInTitle = charsInTitle.Where(x => x.CharacterId > 0).Select(x => x.CharacterId).Distinct().Count();
                    if (charactersInTitle < MinCharactersInTitlePack)
                    {
                        return Error($"{discordUser.Mention} nie można kupić pakietu z tytułu z mniejszą liczbą postaci niż {MinCharactersInTitlePack}.");
                    }
                    unitCost = GetTitlePackCost(charactersInTitle, thisItem.Cost);
                    boosterPackTitleName = $" ({titleInfo.Title})";
                    boosterPackTitleId = titleInfo.Id;
                    break;

                case ItemType.SeasonBoosterPack:
                    var season = await _shinden.GetCurrentSeasonAsync();
                    if (season == null || season.Characters.Count == 0)
                    {
                        return Error($"{discordUser.Mention} nie udało się pobrać obecnego sezonu z Shindena, spróbuj później.");
                    }
                    boosterPackTitleName = $" ({season.Name()})";
                    boosterPackSeason = season.Key;
                    break;

                case ItemType.PreAssembledAsuna:
                case ItemType.PreAssembledGintoki:
                case ItemType.PreAssembledMegumin:
                    if (itemCount > 1)
                    {
                        return Error($"{discordUser.Mention} można kupić tylko jeden taki przedmiot.");
                    }
                    break;

                default:
                    break;
            }

            return (null, new ShopPurchase
            {
                Type = type,
                Item = thisItem,
                Number = selectedItem,
                Count = itemCount,
                Cost = GetShopCost(itemCount, unitCost),
                CustomCost = unitCost != thisItem.Cost,
                Characters = charactersInTitle,
                TitleId = boosterPackTitleId,
                PackName = boosterPackTitleName,
                Season = boosterPackSeason,
            });
        }

        private string GetPurchaseName(ShopPurchase p) => $"{p.Item.Item.Name}{p.PackName}{(p.Count > 1 ? $" x{p.Count}" : "")}";

        private Embed NotEnoughMoney(IUser discordUser, ShopPurchase p)
            => $"{discordUser.Mention} nie posiadasz wystarczającej liczby {GetShopCurrencyName(p.Type)}!{(p.CustomCost ? $" Ten zakup kosztuje {p.Cost} {GetShopCurrencyName(p.Type)}." : "")}"
                .ToEmbedMessage(EMType.Error).Build();

        // asked before a purchase with NeedsConfirmation; a player who cannot afford it gets the error instead
        public async Task<(Embed Question, Embed Error)> GetShopPurchaseQuestionAsync(Config.IConfig config, IUser discordUser, ShopPurchase p)
        {
            using (var db = new Database.DatabaseContext(config))
            {
                var bUser = await db.Users.AsNoTracking().Include(x => x.GameDeck).FirstOrDefaultAsync(x => x.Id == discordUser.Id);
                if (bUser == null || !CheckIfUserCanBuy(p.Type, bUser, p.Cost))
                    return (null, NotEnoughMoney(discordUser, p));
            }

            var characters = p.Characters > 0 ? $"\nPostaci w serii: **{p.Characters}**." : "";
            return ($"{discordUser.Mention} czy na pewno chcesz kupić _{GetPurchaseName(p)}_ za **{p.Cost} {GetShopCurrencyName(p.Type)}**?{characters}\n\nPotwierdź reakcją ✅ albo anuluj ❌."
                .ToEmbedMessage(EMType.Info).Build(), null);
        }

        public async Task<Embed> CompleteShopPurchaseAsync(Config.IConfig config, IUser discordUser, ShopPurchase p)
        {
            var thisItem = p.Item;
            var itemCount = p.Count;
            var realCost = p.Cost;
            var type = p.Type;
            string costInfo = p.CustomCost ? $" za {realCost} {GetShopCurrencyName(type)}" : "";

            using (var db = new Database.DatabaseContext(config))
            {
                var bUser = await db.GetUserOrCreateWithCardsAsync(discordUser.Id, _time);
                if (!CheckIfUserCanBuy(type, bUser, realCost))
                {
                    return NotEnoughMoney(discordUser, p);
                }

                if (thisItem.Item.Type.IsBoosterPack())
                {
                    for (int i = 0; i < itemCount; i++)
                    {
                        var booster = thisItem.Item.Type.ToBoosterPack();
                        if (p.TitleId != 0)
                        {
                            booster.Title = p.TitleId;
                            booster.Name += p.PackName;
                        }
                        if (p.Season != null)
                        {
                            booster.Season = p.Season;
                            booster.Name += p.PackName;
                        }
                        if (booster != null)
                        {
                            booster.CardSourceFromPack = GetBoosterpackSource(type);
                            bUser.GameDeck.BoosterPacks.Add(booster);
                        }
                    }

                    IncreaseMoneySpentOnCards(type, bUser, realCost);
                }
                else if (thisItem.Item.Type.IsPreAssembledFigure())
                {
                    if (bUser.GameDeck.Figures.Any(x => x.PAS == thisItem.Item.Type.ToPASType()))
                    {
                        return $"{discordUser.Mention} masz już taką figurkę.".ToEmbedMessage(EMType.Error).Build();
                    }

                    var figure = thisItem.Item.Type.ToPAFigure(_time.Now());
                    if (figure != null) bUser.GameDeck.Figures.Add(figure);

                    IncreaseMoneySpentOnCards(type, bUser, realCost);
                }
                else
                {
                    bUser.GameDeck.AddItem(thisItem.Item.Type.ToItem(itemCount, thisItem.Item.Quality));
                    IncreaseMoneySpentOnCookies(type, bUser, realCost);
                }

                RemoveMoneyFromUser(type, bUser, realCost);

                // the same label as the shop's can_afford, so sales can be set against it; it stays inside this call
                GameTelemetry.Reason = GetShopItemLabel(type, p.Number, thisItem);
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                return $"{discordUser.Mention} zakupił: _{GetPurchaseName(p)}_{costInfo}.".ToEmbedMessage(EMType.Success).Build();
            }
        }

        public const uint MaxCardLimitIncreasesAtOnce = 20;

        public static string TcPriceText(long cost) => cost == long.MaxValue ? "więcej TC, niż da się zebrać" : $"{cost} TC";

        // charged only while the limit is still the one the price was shown for, so a confirmation never pays another price
        public async Task<Embed> IncreaseCardLimitAsync(Config.IConfig config, IUser discordUser, long fromLimit, uint count)
        {
            using (var db = new Database.DatabaseContext(config))
            {
                var bUser = await db.GetUserOrCreateSimpleAsync(discordUser.Id, _time);
                if (bUser.GameDeck.MaxNumberOfCards != fromLimit)
                    return $"{discordUser.Mention} twój limit kart zmienił się od wyceny, sprawdź cenę jeszcze raz.".ToEmbedMessage(EMType.Error).Build();

                var cost = bUser.GameDeck.CalculatePriceOfIncMaxCardCount(count);
                if (bUser.TcCnt < cost)
                    return $"{discordUser.Mention} nie masz wystarczającej liczby TC, aby zwiększyć limit o {100 * count}, potrzebujesz {TcPriceText(cost)}.".ToEmbedMessage(EMType.Error).Build();

                bUser.TcCnt -= cost;
                bUser.GameDeck.MaxNumberOfCards += 100 * count;

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                return $"{discordUser.Mention} powiększył swój limit kart do {bUser.GameDeck.MaxNumberOfCards} za {cost} TC.".ToEmbedMessage(EMType.Success).Build();
            }
        }

        // charged only while the gallery is still the size the price was shown for
        public async Task<Embed> IncreaseGalleryLimitAsync(Config.IConfig config, IUser discordUser, int fromSlots, uint count)
        {
            using (var db = new Database.DatabaseContext(config))
            {
                var bUser = await db.GetUserOrCreateSimpleAsync(discordUser.Id, _time);
                if (bUser.GameDeck.CardsInGallery != fromSlots)
                    return $"{discordUser.Mention} twój limit galerii zmienił się od wyceny, sprawdź cenę jeszcze raz.".ToEmbedMessage(EMType.Error).Build();

                if (!bUser.GameDeck.CanIncGalleryLimit(count))
                    return $"{discordUser.Mention} nie można aż tak zwiększyć limitu.".ToEmbedMessage(EMType.Error).Build();

                var cost = bUser.GameDeck.CalculatePriceOfIncGallery(count);
                if (bUser.TcCnt < cost)
                    return $"{discordUser.Mention} nie masz wystarczającej liczby TC, potrzebujesz {TcPriceText(cost)}.".ToEmbedMessage(EMType.Error).Build();

                bUser.TcCnt -= cost;
                bUser.GameDeck.CardsInGallery += UserExtension.GallerySlotsPerPurchase * (int)count;

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.User(bUser.Id) });

                return $"{discordUser.Mention} powiększył swój limit kart w galerii do {bUser.GameDeck.CardsInGallery} za {cost} TC.".ToEmbedMessage(EMType.Success).Build();
            }
        }

        public double GetExpToUpgrade(Card toUp, Card toSac)
        {
            double rExp = 30f / 5f;

            if (toUp.Character == toSac.Character)
                rExp *= 10f;

            var sacVal = (int)toSac.Rarity;
            var upVal = (int)toUp.Rarity;
            var diff = upVal - sacVal;

            if (diff < 0)
            {
                diff = -diff;
                for (int i = 0; i < diff; i++) rExp /= 2;
            }
            else if (diff > 0)
            {
                for (int i = 0; i < diff; i++) rExp *= 1.5;
            }

            if (toUp.Curse == CardCurse.LoweredExperience || toSac.Curse == CardCurse.LoweredExperience)
                rExp /= 5;

            return rExp;
        }

        static public FightWinner GetFightWinner(Card card1, Card card2)
        {
            var FAcard1 = GetExpectedFA(card1, card2);
            var FAcard2 = GetExpectedFA(card2, card1);

            var c1Health = card1.GetHealthWithPenalty();
            var c2Health = card2.GetHealthWithPenalty();
            var atkTk1 = c1Health / FAcard2;
            var atkTk2 = c2Health / FAcard1;

            var winner = FightWinner.Draw;
            if (atkTk1 > atkTk2 + 0.3) winner = FightWinner.Card1;
            if (atkTk2 > atkTk1 + 0.3) winner = FightWinner.Card2;

            return winner;
        }

        public const double UltimateMinDamageShare = 0.15;

        static public double GetFA(Card target, Card enemy, bool critical = false)
        {
            double atk1 = target.GetAttackWithBonus();
            if (!target.HasImage()) atk1 -= atk1 * 20 / 100;

            double def2 = enemy.GetDefenceWithBonus();
            if (!enemy.HasImage()) def2 -= def2 * 20 / 100;

            return GetBaseDamage(atk1, def2, target.FromFigure || enemy.FromFigure, critical) * GetDereDmgMultiplier(target, enemy);
        }

        // average damage with critical hits counted in, for fights resolved without rolling
        static public double GetExpectedFA(Card target, Card enemy)
        {
            var chance = target.GetCritChance() / 100;
            return (1 - chance) * GetFA(target, enemy) + chance * GetFA(target, enemy, true);
        }

        public const double CriticalMultiplier = 1.5;

        // normal cards treat defence as a percentage, once an ultimate card fights it is subtracted from the attack
        static public double GetBaseDamage(double attack, double defence, bool ultimateInvolved, bool critical = false)
        {
            double damage;
            if (!ultimateInvolved)
            {
                // halving a percentage defence would multiply the damage many times, so a critical hit only multiplies it
                if (defence > 99) defence = 99;
                damage = attack * (100 - defence) / 100;
            }
            else
            {
                // a critical hit does not lower the defence: against a tank it then dealt five times a normal hit and precision decided the fight
                // defence above the enemy's attack would make an ultimate card almost immortal
                damage = Math.Max(attack - defence, attack * UltimateMinDamageShare);
            }

            if (damage < 1) damage = 1;
            return critical ? damage * CriticalMultiplier : damage;
        }

        static public int RandomizeAttack(Rarity rarity)
            => Fun.GetRandomValue(rarity.GetAttackMin(), rarity.GetAttackMax() + 1);

        static public int RandomizeDefence(Rarity rarity)
            => Fun.GetRandomValue(rarity.GetDefenceMin(), rarity.GetDefenceMax() + 1);

        static public int RandomizeHealth(Card card)
        {
            int minHp = card.Rarity.GetHealthMin();
            int maxHp = Math.Max(minHp, card.GetHealthMax());
            return Fun.GetRandomValue(minHp, maxHp + 1);
        }

        static public Dere RandomizeDere() => Fun.GetOneRandomFrom(_dereToRandomize);

        static public long RerollDereUntil(Card card, Dere target, long available, Func<Dere> roll)
        {
            long used = 0;
            while (used < available)
            {
                ++used;
                card.Dere = roll();
                if (card.Dere == target)
                    break;
            }
            return used;
        }

        static public Card GenerateNewCard(string name, string title, string image, Rarity rarity,
            DateTime creationTime)
        {
            var card = new Card
            {
                Defence = RandomizeDefence(rarity),
                Attack = RandomizeAttack(rarity),
                Expedition = CardExpedition.None,
                ExpeditionEndDate = creationTime,
                QualityOnStart = Quality.Broken,
                CustomImageDate = creationTime,
                ExpeditionDate = creationTime,
                PAS = PreAssembledFigure.None,
                CreationDate = creationTime,
                StarStyle = StarStyle.Full,
                Source = CardSource.Other,
                Quality = Quality.Broken,
                FixedCustomImageCnt = 0,
                IsAnimatedImage = false,
                Title = title ?? "????",
                Tags = new List<Tag>(),
                Dere = RandomizeDere(),
                Curse = CardCurse.None,
                RarityOnStart = rarity,
                CustomBorder = null,
                FromFigure = false,
                CustomImage = null,
                BorderOverflow = 0,
                IsTradable = true,
                BorderVariant = 0,
                WhoWantsCount = 0,
                FirstIdOwner = 1,
                DefenceBonus = 0,
                RateNegative = 0,
                RatePositive = 0,
                HealthBonus = 0,
                AttackBonus = 0,
                UpgradesCnt = 2,
                LastIdOwner = 0,
                MarketValue = 1,
                Rarity = rarity,
                EnhanceCnt = 0,
                Unique = false,
                InCage = false,
                RestartCnt = 0,
                Active = false,
                CardPower = 0,
                Character = 0,
                Affection = 0,
                Image = null,
                FigureId = 0,
                Fatigue = 0,
                Name = name,
                Health = 0,
                ExpCnt = 0,
            };

            if (!string.IsNullOrEmpty(image))
                card.Image = image;

            card.Health = RandomizeHealth(card);

            _ = card.CalculateCardPower();

            return card;
        }

        public Card GenerateNewCard(IUser user, ICharacterInfo character, Rarity rarity, Quality quality)
        {
            var card = GenerateNewCard(user, character, (quality != Quality.Broken) ? Rarity.SSS : rarity);

            card.FromFigure = quality != Quality.Broken;
            card.QualityOnStart = quality;
            card.Quality = quality;

            return card;
        }

        public Card GenerateNewCard(IUser user, ICharacterInfoTitle character, Rarity rarity, Quality quality)
        {
            var card = GenerateNewCard(user, character, (quality != Quality.Broken) ? Rarity.SSS : rarity);

            card.FromFigure = quality != Quality.Broken;
            card.QualityOnStart = quality;
            card.Quality = quality;

            return card;
        }

        public Card GenerateNewCard(IUser user, ICharacterInfoTitle character, Rarity rarity)
        {
            var card = GenerateNewCard(character.ToString(), character.TitleName,
                character.HasImage ? character.PictureUrl : string.Empty, rarity, _time.Now());

            card.Character = character.Id;

            if (user != null)
                card.FirstIdOwner = user.Id;

            return card;
        }

        public Card GenerateNewCard(IUser user, ICharacterInfo character, Rarity rarity)
        {
            var card = GenerateNewCard(character.ToString(),
                character?.Relations?.OrderBy(x => x.Id)?.FirstOrDefault()?.Title ?? "????",
                character.HasImage ? character.PictureUrl : string.Empty, rarity, _time.Now());

            card.Character = character.Id;

            if (user != null)
                card.FirstIdOwner = user.Id;

            return card;
        }

        public Card GenerateNewCard(IUser user, string characterName, string titleName, ulong charId)
        {
            var card = GenerateNewCard(characterName, titleName, string.Empty, RandomizeRarity(), _time.Now());

            card.Character = charId;

            if (user != null)
                card.FirstIdOwner = user.Id;

            return card;
        }

        public Card GenerateNewCard(IUser user, ICharacterInfoTitle character)
            => GenerateNewCard(user, character, RandomizeRarity());

        public Card GenerateNewCard(IUser user, ICharacterInfo character)
            => GenerateNewCard(user, character, RandomizeRarity());

        public Card GenerateNewCard(IUser user, ICharacterInfoTitle character, List<Rarity> rarityExcluded)
            => GenerateNewCard(user, character, RandomizeRarity(rarityExcluded));

        public Card GenerateNewCard(IUser user, ICharacterInfo character, List<Rarity> rarityExcluded)
            => GenerateNewCard(user, character, RandomizeRarity(rarityExcluded));

        private int ScaleNumber(int oMin, int oMax, int nMin, int nMax, int value)
        {
            var m = (double)(nMax - nMin) / (double)(oMax - oMin);
            var c = (oMin * m) - nMin;

            return (int)((m * value) - c);
        }

        public int GetAttactAfterLevelUp(Rarity oldRarity, int oldAtk)
        {
            var newRarity = oldRarity - 1;
            var newMax = newRarity.GetAttackMax();
            var newMin = newRarity.GetAttackMin();
            var range = newMax - newMin;

            var oldMax = oldRarity.GetAttackMax();
            var oldMin = oldRarity.GetAttackMin();

            var relNew = ScaleNumber(oldMin, oldMax, newMin, newMax, oldAtk);
            var relMin = relNew - (range * 6 / 100);
            var relMax = relNew + (range * 8 / 100);

            var nAtk = Fun.GetRandomValue(relMin, relMax + 1);
            if (nAtk > newMax) nAtk = newMax;
            if (nAtk < newMin) nAtk = newMin;

            return nAtk;
        }

        public int GetDefenceAfterLevelUp(Rarity oldRarity, int oldDef)
        {
            var newRarity = oldRarity - 1;
            var newMax = newRarity.GetDefenceMax();
            var newMin = newRarity.GetDefenceMin();
            var range = newMax - newMin;

            var oldMax = oldRarity.GetDefenceMax();
            var oldMin = oldRarity.GetDefenceMin();

            var relNew = ScaleNumber(oldMin, oldMax, newMin, newMax, oldDef);
            var relMin = relNew - (range * 6 / 100);
            var relMax = relNew + (range * 8 / 100);

            var nDef = Fun.GetRandomValue(relMin, relMax + 1);
            if (nDef > newMax) nDef = newMax;
            if (nDef < newMin) nDef = newMin;

            return nDef;
        }

        // a hit that kills its target passes the unused part on to one more card of the same deck, which can dodge it but passes nothing further
        public static bool Strike(RoundInfo round, CardWithHealth attacker, CardWithHealth target, bool secondStrike, IEnumerable<CardWithHealth> fighters = null)
        {
            var info = new AttackInfo { AtkCardId = attacker.Card.Id, DefCardId = target.Card.Id, SecondStrike = secondStrike };
            var excess = Hit(round, attacker, target, info, null, 1);
            if (info.Dodged)
                return false;

            var next = fighters?.Where(x => x != target && x.Health > 0 && x.Card.GameDeckId == target.Card.GameDeckId).ToList();
            if (excess > 0 && next?.Count > 0)
            {
                var carried = Fun.GetOneRandomFrom(next);
                Hit(round, attacker, carried, new AttackInfo { AtkCardId = attacker.Card.Id, DefCardId = carried.Card.Id, Carried = true }, info.Critical, excess);
            }
            return true;
        }

        // returns the part of the hit left over after killing the target
        private static double Hit(RoundInfo round, CardWithHealth attacker, CardWithHealth target, AttackInfo info, bool? critical, double share)
        {
            round.Fights.Add(info);

            var dodgeChance = target.Card.GetDodgeChance(attacker.Card);
            if (dodgeChance > 0 && Fun.TakeATry(dodgeChance))
            {
                info.Dodged = true;
                info.TargetHp = target.Health;
                return 0;
            }

            // a front card shields the others and cannot hit critically
            info.Critical = critical ?? (!attacker.Front && Fun.TakeATry(attacker.Card.GetCritChance()));
            var dmg = GetFA(attacker.Card, target.Card, info.Critical) * share;
            if (attacker.Card.Dere == Dere.Yandere && attacker.Health < attacker.MaxHealth * DereAbility.YandereRageBelow)
            {
                dmg *= DereAbility.YandereRageMultiplier;
                info.Rage = true;
            }
            if (target.Card.Dere == Dere.Tsundere && target.Health < target.MaxHealth * DereAbility.TsundereGuardBelow)
            {
                dmg *= DereAbility.TsundereGuardMultiplier;
                info.Guarded = true;
            }

            info.Dmg = dmg;
            var before = target.Health;
            target.Health -= dmg;
            if (target.Health < 1)
                target.Health = 0;
            var excess = dmg > before ? (dmg - before) / dmg : 0;

            if (target.Card.Dere == Dere.Deredere && !target.Healed && target.Health > 0 && target.Health < target.MaxHealth * DereAbility.DeredereHealBelow)
            {
                target.Health += target.MaxHealth * DereAbility.DeredereHeal;
                target.Healed = true;
                info.Healed = true;
            }
            info.TargetHp = target.Health;

            var hpSnap = round.Cards.FirstOrDefault(x => x.CardId == target.Card.Id);
            if (hpSnap == null)
                round.Cards.Add(new HpSnapshot { CardId = target.Card.Id, Hp = target.Health });
            else
                hpSnap.Hp = target.Health;

            return excess;
        }

        public string GetDeathLog(FightHistory fight, List<PlayerInfo> players)
        {
            string deathLog = "";
            for (int i = 0; i < fight.Rounds.Count; i++)
            {
                var dead = fight.Rounds[i].Cards.Where(x => x.Hp <= 0);
                if (dead.Count() > 0)
                {
                    deathLog += $"**Runda {i + 1}**:\n";
                    foreach (var d in dead)
                    {
                        var thisCard = players.First(x => x.Cards.Any(c => c.Id == d.CardId)).Cards.First(x => x.Id == d.CardId);
                        deathLog += $"❌ {thisCard.GetString(true, false, true, true, hideStats: true)}\n";
                    }
                    deathLog += "\n";
                }
            }
            return deathLog + CriticalHitsLine(fight, players) + AbilitiesLine(fight, players);
        }

        public static string AbilitiesLine(FightHistory fight, List<PlayerInfo> players)
        {
            var attacks = fight.Rounds.SelectMany(x => x.Fights).ToList();
            var perPlayer = new List<string>();
            foreach (var player in players)
            {
                bool Own(ulong id) => player.Cards.Any(c => c.Id == id);
                var events = new List<string>();
                var dodges = attacks.Count(x => x.Dodged && Own(x.DefCardId));
                var secondStrikes = attacks.Count(x => x.SecondStrike && Own(x.AtkCardId));
                var heals = attacks.Count(x => x.Healed && Own(x.DefCardId));
                if (dodges > 0) events.Add($"uniki {dodges}");
                if (secondStrikes > 0) events.Add($"drugie ciosy {secondStrikes}");
                if (heals > 0) events.Add($"leczenie {heals}");
                if (events.Count > 0)
                    perPlayer.Add($"{player.User?.Username ?? "????"} {string.Join(", ", events)}");
            }

            return perPlayer.Count == 0 ? "" : $"✨ Zdolności: {string.Join(" · ", perPlayer)}\n";
        }

        public static string GetFightLogFileName(DateTime date, List<PlayerInfo> players)
            => $"{date:yyyy-MM-dd_HH-mm-ss}_{string.Join("_vs_", players.Select(p => FightLogNamePart(p.User?.Username)))}.txt";

        internal static string FightLogNamePart(string name)
        {
            var part = new string((name ?? "").Where(c => c < 128 && (char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.')).Take(32).ToArray());
            return part.Length == 0 ? "gracz" : part;
        }

        public static string GetFullFightLog(FightHistory fight, List<PlayerInfo> players)
        {
            string PlayerName(PlayerInfo p) => p.User?.Username ?? "????";
            var owners = players.SelectMany(p => p.Cards.Select(c => (Card: c, Player: PlayerName(p))))
                .GroupBy(x => x.Card.Id).ToDictionary(g => g.Key, g => g.First());
            string Label(ulong id) => owners.TryGetValue(id, out var o) ? $"{o.Card.Name} [{o.Player}]" : $"{id}";
            string MaxHp(ulong id) => owners.TryGetValue(id, out var o) ? $"{o.Card.GetHealthWithPenalty()}" : "?";

            var log = new StringBuilder();
            log.AppendLine($"Pojedynek: {string.Join(" vs ", players.Select(PlayerName))}");
            log.AppendLine();
            log.AppendLine("Karty na start (karty z przodu są celem dwa razy częściej i nie trafiają krytycznie)");
            foreach (var player in players)
            {
                log.AppendLine($"{PlayerName(player)}:");
                var front = DeckLines.GetFrontCards(player.Cards);
                foreach (var card in player.Cards.OrderBy(x => front.Contains(x.Id) ? 0 : 1))
                {
                    var line = $"{(front.Contains(card.Id) ? "przód" : "tył")}{(card.Line == CardLine.Auto ? " (auto)" : "")}";
                    log.AppendLine($"  {card.Name} (WID {card.Id}, {card.GetCardRealRarity()}) · {line} · {card.Dere} · życie {card.GetHealthWithPenalty()} · atak {card.GetAttackWithBonus()}"
                        + $" · obrona {card.GetDefenceWithBonus()} · precyzja {card.GetCritChance():0.#}% · moc {card.CalculateCardPower():0}");
                    var ability = card.GetAbilityDescription();
                    if (ability != null)
                        log.AppendLine($"     zdolność: {ability}");
                    if (!card.HasImage())
                        log.AppendLine("     bez obrazka: atak i obrona słabsze o 20% w walce");
                }
            }

            for (int i = 0; i < fight.Rounds.Count; i++)
            {
                log.AppendLine();
                log.AppendLine($"Runda {i + 1}");
                foreach (var attack in fight.Rounds[i].Fights)
                {
                    var who = $"{(attack.SecondStrike ? "⚔ drugi cios: " : "")}{(attack.Carried ? "↪ nadwyżka: " : "")}{Label(attack.AtkCardId)} → {Label(attack.DefCardId)}";
                    if (attack.Dodged)
                    {
                        log.AppendLine($"  {who}: unik");
                        continue;
                    }

                    var notes = new List<string>();
                    if (attack.Critical) notes.Add("krytyk");
                    if (attack.Rage) notes.Add("szał Yandere");
                    if (attack.Guarded) notes.Add("osłona Tsundere");
                    var noteText = notes.Count > 0 ? $" ({string.Join(", ", notes)})" : "";
                    log.AppendLine($"  {who}: {attack.Dmg:0.#} obrażeń{noteText} · zostało {attack.TargetHp:0.#}/{MaxHp(attack.DefCardId)}");
                    if (attack.Healed)
                        log.AppendLine($"  {Label(attack.DefCardId)} leczy się (Deredere)");
                    if (attack.TargetHp <= 0)
                        log.AppendLine($"  ✖ {Label(attack.DefCardId)} pada");
                }
            }

            log.AppendLine();
            log.AppendLine(fight.Winner == null ? "Wynik: remis" : $"Wynik: wygrywa {PlayerName(fight.Winner)}");
            return log.ToString();
        }

        public static string CriticalHitsLine(FightHistory fight, List<PlayerInfo> players)
        {
            var critical = fight.Rounds.SelectMany(x => x.Fights).Where(x => x.Critical && !x.Carried).Select(x => x.AtkCardId).ToList();
            if (critical.Count == 0)
                return "";

            var perPlayer = players.Select(p => (Name: p.User?.Username ?? "????", Count: critical.Count(id => p.Cards.Any(c => c.Id == id))))
                .Where(x => x.Count > 0).Select(x => $"{x.Name} {x.Count}");
            return $"💥 Trafienia krytyczne: {string.Join(" · ", perPlayer)}\n";
        }

        public FightHistory MakeFightAsync(List<PlayerInfo> players, bool oneCard = false)
        {
            var totalCards = new List<CardWithHealth>();

            foreach (var player in players)
            {
                var front = DeckLines.GetFrontCards(player.Cards);
                foreach (var card in player.Cards)
                {
                    var health = card.GetHealthWithPenalty();
                    totalCards.Add(new CardWithHealth() { Card = card, Health = health, MaxHealth = health, Front = front.Contains(card.Id) });
                }
            }

            var rounds = new List<RoundInfo>();
            bool fight = true;

            while (fight)
            {
                var round = new RoundInfo();
                totalCards = totalCards.RandomOrder().ToList();

                foreach (var card in totalCards)
                {
                    if (card.Health <= 0)
                        continue;

                    var enemies = totalCards.Where(x => x.Health > 0 && x.Card.GameDeckId != card.Card.GameDeckId).ToList();
                    if (enemies.Count() > 0)
                    {
                        Strike(round, card, DeckLines.PickTarget(enemies, x => x.Front), false, totalCards);

                        // on its own turn, so the bonus does not grow with the number of enemies hitting it
                        if (card.Card.Dere == Dere.Bodere && card.Health > 0 && Fun.TakeATry(DereAbility.BodereSecondStrikeChance))
                        {
                            enemies = enemies.Where(x => x.Health > 0).ToList();
                            if (enemies.Count > 0)
                                Strike(round, card, DeckLines.PickTarget(enemies, x => x.Front), true, totalCards);
                        }
                    }
                }

                rounds.Add(round);

                if (oneCard)
                {
                    fight = totalCards.Count(x => x.Health > 0) > 1;
                }
                else
                {
                    var alive = totalCards.Where(x => x.Health > 0).Select(x => x.Card);
                    var one = alive.FirstOrDefault();
                    if (one == null) break;

                    fight = alive.Any(x => x.GameDeckId != one.GameDeckId);
                }
            }

            PlayerInfo winner = null;
            var win = totalCards.Where(x => x.Health > 0).Select(x => x.Card).FirstOrDefault();

            if (win != null)
                winner = players.FirstOrDefault(x => x.Cards.Any(c => c.GameDeckId == win.GameDeckId));

            return new FightHistory(winner) { Rounds = rounds };
        }

        public List<Embed> GetActiveList(IEnumerable<Card> list)
        {
            var page = 0;
            var msg = new List<Embed>();
            var cards = list.ToList();
            var front = DeckLines.GetFrontCards(cards);
            var cardsStrings = cards.OrderBy(x => front.Contains(x.Id) ? 0 : 1)
                .Select(x => $"**{(front.Contains(x.Id) ? "przód" : "tył")}**{(x.Line == CardLine.Auto ? " (auto)" : "")} · {x.GetString(false, false, true)} · moc {x.CardPower:0}").ToList();
            var perPage = cardsStrings.SplitList(10);
            var deckPower = UserExtension.CombineCardPowers(cards.Select(x => x.CalculateCardPower()));

            foreach (var p in perPage)
            {
                msg.Add(new EmbedBuilder()
                {
                    Color = EMType.Info.Color(),
                    Title = "Aktywne karty",
                    Footer = new EmbedFooterBuilder().WithText($"Strona {++page} z {perPage.Count} · moc talii {deckPower:0} · linię zmienisz poleceniem linia"),
                    Description = string.Join("\n", p).TrimToLength(),
                }.Build());
            }

            return msg;
        }

        public Task<ICharacterInfoTitle> IsInPoolAsync(CharacterPoolType type, ulong id)
            => _shinden.FindInPoolAsync(type, id);

        public Task<(ICharacterInfoTitle CharInfo, string Code)> GetRandomCharacterAsync(CharacterPoolType type)
            => _shinden.GetRandomCharacterAsync(type);

        private bool FileIsTooBigToSend(string file)
        {
            return File.Exists(file) && (new FileInfo(file).Length / 1000 / 1000) > 25;
        }

        public async Task<string> GetWaifuProfileImageAsync(Card card, ITextChannel trashCh)
        {
            var uri = await GetCardProfileUrlIfExistAsync(card);
            var url = Api.Models.CardFinalView.GetCardProfileInShindenUrl(card);
            if (!card.IsAnimatedImage || (card.IsAnimatedImage && !FileIsTooBigToSend(uri)))
            {
                try
                {
                    var fs = await trashCh.SendFileWithRetryAsync(uri);
                    url = fs.Attachments.First().Url;
                }
                catch (Exception ex)
                {
                    _logger.LogError($"Waifu: sending file: {ex.Message}");
                }
            }
            return url;
        }

        public async Task<List<Embed>> GetWaifuFromCharacterSearchResult(string title, IEnumerable<Card> cards, bool mention, SocketGuild guild = null, bool shindenUrls = false, bool tldr = false)
        {
            var list = new List<Embed>();
            var cardList = cards.ToList();
            var userCache = mention ? null : await BuildUserCacheAsync(cardList, guild);

            var contentString = new MessageContent().Append($"{title} **[{cardList.Count}]**\n\n");
            foreach (var card in cardList.Select(async (x, i) => $"{i+1}: " + await GetCardInfo(x, mention, guild, shindenUrls, tldr, userCache)))
            {
                AppendMessage(list, contentString, await card);
            }

            list.Add(new EmbedBuilder()
            {
                Color = EMType.Info.Color(),
                Description = contentString.ToString()
            }.Build());

            return list;
        }

        public async Task<List<Embed>> GetWaifuFromCharacterTitleSearchResultAsync(IEnumerable<Card> cards, bool mention, SocketGuild guild = null, bool shindenUrls = false, bool tldr = false)
        {
            var list = new List<Embed>();
            var cardList = cards.ToList();
            var userCache = mention ? null : await BuildUserCacheAsync(cardList, guild);
            var characters = cardList.GroupBy(x => x.Character);

            var contentString = new MessageContent();
            foreach (var cardsG in characters)
            {
                var fC = cardsG.First();
                if (tldr) AppendMessage(list, contentString, $"\n{fC.Name} ({fC.Character}) {fC.GetCharacterUrl()} ({fC.WhoWantsCount})\n");
                else AppendMessage(list, contentString, $"\n**{fC.GetNameWithUrl()}** (KC: {fC.WhoWantsCount}) **[{cardsG.Count()}]**\n");

                foreach (var card in cardsG.Select(async (x, i) => $"{i+1}: " + await GetCardInfo(x, mention, guild, shindenUrls, tldr, userCache)))
                {
                    AppendMessage(list, contentString, await card);
                }
            }

            list.Add(new EmbedBuilder()
            {
                Color = EMType.Info.Color(),
                Description = contentString.ToString()
            }.Build());

            return list;
        }

        private async Task<IReadOnlyDictionary<ulong, IUser>> BuildUserCacheAsync(IEnumerable<Card> cards, SocketGuild guild)
        {
            var cache = new Dictionary<ulong, IUser>();
            foreach (var id in cards.Select(x => x.GameDeckId).Distinct())
            {
                if (id == 1 || guild?.GetUser(id) != null)
                    continue;

                var user = await _client.GetUserAsync(id);
                if (user != null) cache[id] = user;
            }
            return cache;
        }

        private async Task<string> GetCardInfo(Card card, bool mention, SocketGuild guild, bool shindenUrls, bool tldr,
            IReadOnlyDictionary<ulong, IUser> userCache = null)
        {
            var mark = card.GameDeck.GetActiveMark(_time.Now());
            if (mention)
            {
                var userId = card.GameDeckId == 1 ? (guild?.CurrentUser?.Id ?? 1) : card.GameDeckId;
                if (tldr) return $"{userId}{mark}: {card.Id} {card.GetCardRealRarity()} {card.GetStatusIcons(_tags)} {card.GetPocketUrl()}\n";
                return $"<@{userId}>{mark}: {card.GetIdWithUrl()} **{card.GetCardRealRarity()}** {card.GetStatusIcons(_tags)}\n";
            }

            IUser user = guild?.GetUser(card.GameDeckId);
            if (user == null && userCache != null)
                userCache.TryGetValue(card.GameDeckId, out user);
            user ??= await _client.GetUserAsync(card.GameDeckId);
            if (tldr) return $"{user?.GetUserNickInGuild()}{mark}: {card.Id} {card.GetCardRealRarity()} {card.GetStatusIcons(_tags)} {card.GetPocketUrl()}\n";

            if (!shindenUrls || card?.GameDeck?.User?.Shinden == 0 || card?.GameDeckId == 1)
                return $"{user?.GetUserNickInGuild() ?? "????"}{mark}: {card.GetIdWithUrl()} **{card.GetCardRealRarity()}** {card.GetStatusIcons(_tags)}\n";

            return $"[{user?.GetUserNickInGuild() ?? "????"}]({card.GameDeck.User.GetAlterProfileUrl()}){mark}:{card.GetIdWithUrl()} **{card.GetCardRealRarity()}** {card.GetStatusIcons(_tags)}\n";
        }

        private void AppendMessage(List<Embed> embeds, MessageContent currentContent, string nextPart) =>
            _helper.AppendMessage(embeds, currentContent, nextPart);

        // packs are numbered with the same names together, groups in the order their first pack came;
        // every pack list and opening (Discord and API) must use it so the numbers match
        public static List<BoosterPack> OrderPacksForNumbering(IEnumerable<BoosterPack> packs)
            => packs.OrderBy(x => x.Id).GroupBy(x => x.Name).SelectMany(x => x).ToList();

        public const int MaxCardsFromOpenedPacks = 20;

        // the first pack is always counted, so a pack that does not fit still gets its usual error
        public static int CountSamePacksToOpen(List<BoosterPack> orderedPacks, int first, int maxCards)
        {
            int count = 1;
            int cards = orderedPacks[first].CardCnt;
            while (first + count < orderedPacks.Count && orderedPacks[first + count].Name == orderedPacks[first].Name
                && cards + orderedPacks[first + count].CardCnt <= maxCards)
            {
                cards += orderedPacks[first + count].CardCnt;
                count++;
            }
            return count;
        }

        public Embed GetBoosterPackList(SocketUser user, List<BoosterPack> packs) => new EmbedBuilder
        {
            Color = EMType.Info.Color(),
            Description = $"{user.Mention} twoje pakiety:\n\n{Moderator.JoinWithinLimit(GetBoosterPackLines(packs), 3000, "\n")}"
        }.Build();

        public static List<string> GetBoosterPackLines(List<BoosterPack> packs)
        {
            int groupCnt = 0;
            int startGroup = 1;
            string groupName = "";
            var packLines = new List<string>();
            for (int i = 0; i < packs.Count + 1; i++)
            {
                if (i == packs.Count || groupName != packs[i].Name)
                {
                    if (groupName != "")
                    {
                        string count = groupCnt > 0 ? $"{startGroup}-{startGroup + groupCnt}" : $"{startGroup}";
                        packLines.Add($"**[{count}]** {groupName}");
                    }
                    if (i != packs.Count)
                    {
                        groupName = packs[i].Name;
                        startGroup = i + 1;
                        groupCnt = 0;
                    }
                }
                else ++groupCnt;
            }
            return packLines;
        }

        public string NormalizeItemFilter(string filter)
        {
            var quality = _qualityNamesList.FirstOrDefault(x => x.Equals(filter, StringComparison.CurrentCultureIgnoreCase));
            if (!string.IsNullOrEmpty(quality))
                return ((Quality)Enum.Parse(typeof(Quality), quality)).ToName();

            if (_greekLetersAsQuality.TryGetValue(filter.ToLower(), out var qua))
                return qua.ToName();

            return filter;
        }

        public List<Embed> GetItemList(SocketUser user, IEnumerable<Item> items, string filter = "", bool hideFigureItems = false)
        {
            var pages = new List<Embed>();
            var list = items.ToItemList(filter, hideFigureItems).SplitList(50);
            var hiddenCnt = hideFigureItems ? items.CountFigureCreationItems(filter) : 0;
            var showsFigureItems = !hideFigureItems && items.Any(x => x.Type.IsFigureCreationItem() && x.Quality != Quality.Broken);

            for (int i = 0; i < list.Count; i++)
            {
                var embed = new EmbedBuilder
                {
                    Color = EMType.Info.Color(),
                    Description = $"{user.Mention} twoje przedmioty **({i + 1}/{list.Count})**:\n\n{string.Join("\n", list[i]).TrimToLength()}"
                };

                if (hiddenCnt > 0)
                    embed.WithFooter(ItemExtension.GetHiddenFigureItemsInfo(hiddenCnt));
                else if (showsFigureItems)
                    embed.WithFooter($"Jakość: {FigureExtension.QualityOrder} (od najsłabszej)");

                pages.Add(embed.Build());
            }

            return pages;
        }

        private const int SeasonCharacterAttempts = 3;

        // a pack of a season Shinden does not have falls back to the current season instead of never opening,
        // while Shinden does not answer the pack stays unopened
        private async Task<List<ulong>> GetCharactersFromSeasonAsync(string key = null)
        {
            if (key != null)
            {
                var result = await _shinden.GetSeasonAsync(key);
                if (result.Season != null && result.Season.Characters.Count > 0)
                    return result.Season.Characters;
                if (!result.NotFound)
                    return null;
            }

            return (await _shinden.GetCurrentSeasonAsync())?.Characters;
        }

        // the daily anime pool already has everything a card needs, Shinden is asked only for characters missing from it
        private async Task<ICharacterInfoTitle> GetSeasonCharacterAsync(ulong id)
        {
            var pooled = await _shinden.FindInPoolAsync(CharacterPoolType.Anime, id);
            if (pooled != null) return pooled;

            return WithTitle(await _shinden.GetCharacterInfoAsync(id));
        }

        // same name, title and picture as a card made straight from the character info
        private static ICharacterInfoTitle WithTitle(ICharacterInfo info)
        {
            return info == null ? null : new PoolCharacter
            {
                Id = info.Id,
                Name = info.ToString(),
                FirstName = info.FirstName,
                LastName = info.LastName,
                TitleName = info.Relations?.OrderBy(x => x.Id)?.FirstOrDefault()?.Title ?? "????",
                HasImage = info.HasImage,
                PictureUrl = info.PictureUrl,
            };
        }

        public async Task<List<Card>> OpenBoosterPackAsync(IUser user, BoosterPack pack, CharacterPoolType poolType)
        {
            int errorCnt = 0;
            var cardsFromPack = new List<Card>();

            for (int i = 0; i < pack.CardCnt; i++)
            {
                ICharacterInfoTitle chara = null;
                if (pack.Characters.Count > 0)
                {
                    var id = pack.Characters.First();
                    if (pack.Characters.Count > 1)
                        id = Fun.GetOneRandomFrom(pack.Characters);

                    chara = WithTitle(await _shinden.GetCharacterInfoAsync(id));
                }
                else if (!string.IsNullOrEmpty(pack.Season))
                {
                    // a character listed in the season may be gone from Shinden, another one is drawn then
                    var charsInSeason = await GetCharactersFromSeasonAsync(pack.Season);
                    for (int attempt = 0; chara == null && attempt < SeasonCharacterAttempts && !charsInSeason.IsNullOrEmpty(); attempt++)
                        chara = await GetSeasonCharacterAsync(Fun.GetOneRandomFrom(charsInSeason));
                }
                else if (pack.Title != 0)
                {
                    var charsInTitle = await _shinden.GetCharactersFromTitleAsync(pack.Title);
                    if (charsInTitle != null && charsInTitle.Count > 0)
                    {
                        var id = Fun.GetOneRandomFrom(charsInTitle).CharacterId;
                        if (id.HasValue)
                        {
                            chara = WithTitle(await _shinden.GetCharacterInfoAsync(id.Value));
                        }
                    }
                    else if (pack.CardSourceFromPack == CardSource.Lottery)
                    {
                        var charsInSeason = await GetCharactersFromSeasonAsync();
                        if (!charsInSeason.IsNullOrEmpty())
                            chara = await GetSeasonCharacterAsync(Fun.GetOneRandomFrom(charsInSeason));
                    }
                }
                else
                {
                    chara = (await GetRandomCharacterAsync(poolType)).CharInfo;
                }

                if (chara != null)
                {
                    var newCard = GenerateNewCard(user, chara, pack.GetExcludedRarities());
                    if (pack.MinRarity != Rarity.E && i == pack.CardCnt - 1)
                        newCard = GenerateNewCard(user, chara, pack.MinRarity);

                    newCard.IsTradable = pack.IsCardFromPackTradable;
                    newCard.Source = pack.CardSourceFromPack;

                    cardsFromPack.Add(newCard);
                }
                else
                {
                    if (++errorCnt > 2)
                        break;
                }
            }

            return cardsFromPack;
        }

        public async Task<string> GenerateAndSaveCardAsync(Card card, CardImageType type = CardImageType.Normal)
            => (await GenerateAndSaveCardAsync(card, type, false, false)).Path;

        // Returns null when the image is not ready within the wait; the drawing goes on and saves it.
        public async Task<string> GetCardImageAsync(Card card, CardImageType type, TimeSpan wait)
        {
            try
            {
                return await GenerateAndSaveCardAsync(card, type).WaitAsync(wait);
            }
            catch (TimeoutException)
            {
                ImageQueue?.CountLateRequest();
                return null;
            }
        }

        public async Task<CardDrawing> DrawInBackgroundAsync(ulong cardId, bool force)
        {
            Card card;
            using (var db = new Database.DatabaseContext(_config))
            {
                card = await db.Cards.AsNoTracking().FirstOrDefaultAsync(x => x.Id == cardId);
            }

            return card == null ? CardDrawing.Removed : await DrawInBackgroundAsync(card, force);
        }

        internal async Task<CardDrawing> DrawInBackgroundAsync(Card card, bool force)
            => (await GenerateAndSaveCardAsync(card, CardImageType.Normal, force, true)).Result;

        // background: a card whose picture could not be downloaded is not saved, so it is not left without it for good;
        // it is drawn when someone wants to see it
        private async Task<(string Path, CardDrawing Result)> GenerateAndSaveCardAsync(Card card, CardImageType type, bool force, bool background)
        {
            var ext = card.IsCardAnimated() ? AnimatedCardExtension : NormalCardExtension;
            string imageLocation = $"{Dir.Cards}/{card.Id}.{ext}";
            string pImageLocation = $"{Dir.CardsInProfiles}/{card.Id}.{ext}";

            // no miniatures are drawn any more, Small gets the full card
            var toReturn = type == CardImageType.Profile ? pImageLocation : imageLocation;

            using (await _cardGenLocker.LockAsync(card.Id))
            {
                // a generation that failed half way leaves some files missing, so all of them are checked, not just the requested one
                var cardMissing = force || !File.Exists(imageLocation);
                var profileMissing = force || !File.Exists(pImageLocation);
                if (!cardMissing && !profileMissing)
                    return (toReturn, CardDrawing.AlreadyDrawn);

                var pictures = new ImageProcessing.CardPictureCache();
                var took = System.Diagnostics.Stopwatch.StartNew();
                SixLabors.ImageSharp.Image image = null;
                Task saving = null;
                Task Saved() => saving ?? Task.CompletedTask;
                try
                {
                    if (cardMissing)
                    {
                        image = await _img.GetWaifuCardAsync(card, pictures);
                        MemoryReport.LogHeavyDrawing(_logger, $"card {card.Id}", image, took.Elapsed);
                        if (background && pictures.HasFailure)
                        {
                            if (force)
                                DeleteCardFiles(card);
                            return (toReturn, CardDrawing.NoPicture);
                        }

                        // the picture is likely there a moment later (e.g. the image host restarts): the card is shown
                        // from a temporary file and drawn again next time, the saved files stay as they were
                        if (pictures.TemporaryFailure)
                        {
                            if (type != CardImageType.Profile)
                                return (SaveTemporaryCard(image, card.Id, ext), CardDrawing.NoPicture);
                        }
                        else if (card.IsCardAnimated())
                        {
                            image.SaveToPath(imageLocation);
                        }
                        else
                        {
                            // saving takes most of the time, so it goes beside drawing and saving the profile version;
                            // animations are not, two of them at once would double the memory of the drawing
                            var drawn = image;
                            saving = Task.Run(() => drawn.SaveToPath(imageLocation));
                        }
                    }

                    if (profileMissing)
                    {
                        took.Restart();
                        using (var cardImage = await _img.GetWaifuInProfileCardAsync(card, pictures))
                        {
                            MemoryReport.LogHeavyDrawing(_logger, $"profile card {card.Id}", cardImage, took.Elapsed);
                            if (background && pictures.HasFailure)
                            {
                                await Saved();
                                if (force)
                                    DeleteCardFiles(card);
                                return (toReturn, CardDrawing.NoPicture);
                            }

                            if (pictures.TemporaryFailure)
                            {
                                await Saved();
                                return (type == CardImageType.Profile ? SaveTemporaryCard(cardImage, card.Id, ext) : toReturn, CardDrawing.NoPicture);
                            }

                            cardImage.SaveToPath(pImageLocation);
                        }
                    }

                    await Saved();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ImageProcessing.IsOutOfMemory(ex)
                        ? MemoryReport.ImageOutOfMemory($"drawing card {card.Id}")
                        : $"Waifu: generating card {card.Id}: {ex.Message}");
                    return (toReturn, CardDrawing.Failed);
                }
                finally
                {
                    // the picture is freed only after its save; when the profile version failed first, that failure is the one logged
                    try { await Saved(); } catch { }
                    image?.Dispose();
                }
            }

            return (toReturn, CardDrawing.Drawn);
        }

        // The picture of the character was replaced on Shinden: cards still holding the old url get the current one, and their
        // saved images, which may have been drawn without the picture, are removed so they are drawn again.
        public async Task MoveCharacterPictureAsync(ulong characterId, string oldUrl, string newUrl)
        {
            using var db = new Database.DatabaseContext(_config);
            var cards = await db.Cards.AsQueryable().Where(x => x.Character == characterId && x.Image == oldUrl).ToListAsync();
            if (cards.Count == 0)
                return;

            foreach (var card in cards)
            {
                card.Image = newUrl;
                DeleteCardImageIfExist(card, false);
            }

            await db.SaveChangesAsync();
            QueryCache.ExpireTag(cards.Select(x => CacheTags.User(x.GameDeckId)).Distinct().ToArray());
        }

        public CardImageQueue ImageQueue { get; set; }

        // redraw: the card stays and is drawn again in the background; not for removed cards or many cards at once
        public void DeleteCardImageIfExist(Card card, bool redraw = true)
        {
            // a drawing in progress may have read the card before this change and save its images after the files are deleted
            var drawing = _cardGenLocker.IsInUse(card.Id);
            DeleteCardFiles(card);

            if (redraw)
                ImageQueue?.Enqueue(card.Id, drawing || _cardGenLocker.IsInUse(card.Id));
        }

        private void DeleteCardFiles(Card card)
        {
            var toRemove = new List<string>()
            {
                $"{Dir.Cards}/{card.Id}.png",
                $"{Dir.CardsMiniatures}/{card.Id}.png",
                $"{Dir.CardsInProfiles}/{card.Id}.png",
                $"{Dir.Cards}/{card.Id}.webp",
                $"{Dir.CardsMiniatures}/{card.Id}.webp",
                $"{Dir.CardsInProfiles}/{card.Id}.webp",
                $"{Dir.Cards}/{card.Id}.gif",
                $"{Dir.CardsMiniatures}/{card.Id}.gif",
                $"{Dir.CardsInProfiles}/{card.Id}.gif",
            };

            try
            {
                foreach (var tr in toRemove)
                {
                    if (File.Exists(tr))
                        File.Delete(tr);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError($"Waifu: deleting card image {card.Id}: {ex.Message}");
            }
        }

        public static readonly TimeSpan TemporaryCardLifetime = TimeSpan.FromMinutes(15);

        // a card without its picture, for this one reply; files older than TemporaryCardLifetime go away on the way
        private string SaveTemporaryCard(SixLabors.ImageSharp.Image image, ulong cardId, string ext)
        {
            try
            {
                var old = DateTime.UtcNow - TemporaryCardLifetime;
                foreach (var file in Directory.EnumerateFiles(Dir.TemporaryCards).Where(x => File.GetLastWriteTimeUtc(x) < old))
                    File.Delete(file);
            }
            catch (Exception ex)
            {
                _logger.LogError($"Waifu: removing old temporary cards: {ex.Message}");
            }

            Directory.CreateDirectory(Dir.TemporaryCards);
            var path = $"{Dir.TemporaryCards}/{cardId}-{Guid.NewGuid():N}.{ext}";
            return image.SaveToPath(path);
        }

        private async Task<string> GetCardUrlIfExistAsync(Card card, bool force = false)
        {
            string ext = card.IsCardAnimated() ? AnimatedCardExtension : NormalCardExtension;
            string imageLocation = $"{Dir.Cards}/{card.Id}.{ext}";
            bool generate = (!File.Exists(imageLocation) || force) && card.Id != 0;
            return generate ? await GenerateAndSaveCardAsync(card) : imageLocation;
        }

        private async Task<string> GetCardProfileUrlIfExistAsync(Card card, bool force = false)
        {
            string ext = card.IsCardAnimated() ? AnimatedCardExtension : NormalCardExtension;
            string imageLocation = $"{Dir.CardsInProfiles}/{card.Id}.{ext}";
            bool generate = (!File.Exists(imageLocation) || force) && card.Id != 0;
            return generate ? await GenerateAndSaveCardAsync(card, CardImageType.Profile) : imageLocation;
        }

        public SafariImage GetRandomSarafiImage()
        {
            SafariImage dImg = null;
            var reader = new Config.JsonFileReader(Dir.GetResource("Poke/List.json"));
            try
            {
                var images = reader.Load<List<SafariImage>>();
                dImg = Fun.GetOneRandomFrom(images);
            }
            catch (Exception ex)
            {
                _logger.LogError($"Waifu: random safari image: {ex.Message}");
            }

            return dImg;
        }

        public async Task<string> GetSafariViewAsync(SafariImage info, Card card, ITextChannel trashChannel)
        {
            string uri = info != null ? info.Uri(SafariImage.Type.Truth) : SafariImage.DefaultUri(SafariImage.Type.Truth);

            using (var cardImage = await _img.GetWaifuCardAsync(card))
            {
                int posX = info != null ? info.GetX() : SafariImage.DefaultX();
                int posY = info != null ? info.GetY() : SafariImage.DefaultY();
                using (var pokeImage = _img.GetCatchThatWaifuImage(cardImage, uri, posX, posY))
                {
                    using (var stream = pokeImage.ToWebpStream())
                    {
                        var msg = await trashChannel.SendFileWithRetryAsync(stream, $"poke.webp");
                        return msg.Attachments.First().Url;
                    }
                }
            }
        }

        public async Task<string> GetSafariViewAsync(SafariImage info, ITextChannel trashChannel)
        {
            string uri = info != null ? info.Uri(SafariImage.Type.Mystery) : SafariImage.DefaultUri(SafariImage.Type.Mystery);
            var msg = await trashChannel.SendFileWithRetryAsync(uri);
            return msg.Attachments.First().Url;
        }

        public async Task<string> GetWaifuCardImageAsync(Card card, ITextChannel trashCh)
        {
            var uri = await GetCardUrlIfExistAsync(card);
            var url = Api.Models.CardFinalView.GetCardBaseInShindenUrl(card);
            if (!card.IsAnimatedImage || (card.IsAnimatedImage && !FileIsTooBigToSend(uri)))
            {
                try
                {
                    var fs = await trashCh.SendFileWithRetryAsync(uri);
                    url = fs.Attachments.First().Url;
                }
                catch (Exception ex)
                {
                    _logger.LogError($"Waifu: sending file: {ex.Message}");
                }
            }
            return url;
        }

        public async Task<Embed> BuildCardImageAsync(Card card, ITextChannel trashChannel, SocketUser owner, bool showStats)
        {
            string imageUrl = showStats ? await GetWaifuCardImageAsync(card, trashChannel) : await GetWaifuProfileImageAsync(card, trashChannel);
            string ownerString = (((owner as SocketGuildUser)?.Nickname ?? owner?.GlobalName) ?? owner?.Username) ?? "????";

            return new EmbedBuilder
            {
                ImageUrl = imageUrl,
                Color = EMType.Info.Color(),
                Description = card.GetString(false, false, true, false, false),
                Footer = new EmbedFooterBuilder
                {
                    Text = $"Należy do: {ownerString}"
                },
            }.Build();
        }

        public async Task<Embed> BuildCardViewAsync(Card card, ITextChannel trashChannel, SocketUser owner)
        {
            string imageUrl = await GetWaifuCardImageAsync(card, trashChannel);
            string ownerString = (((owner as SocketGuildUser)?.Nickname ?? owner?.GlobalName) ?? owner?.Username) ?? "????";
            bool hideScalpelInfo = card.CustomImageDate < _hiddeScalpelBeforeDate;

            return card.GetView(hideScalpelInfo, _tags, _time)
                .WithImageUrl(imageUrl)
                .WithColor(EMType.Info.Color())
                .WithFooter($"Należy do: {ownerString}")
                .Build();
        }

        // the classic full look, kept as its own command on request
        public async Task<Embed> BuildClassicCardViewAsync(Card card, ITextChannel trashChannel, SocketUser owner)
        {
            string imageUrl = await GetWaifuCardImageAsync(card, trashChannel);
            string imgUrls = $"[_obrazek_]({imageUrl})\n[_możesz zmienić obrazek tutaj_]({card.GetCharacterUrl()}/edit_crossroad)";
            string ownerString = (((owner as SocketGuildUser)?.Nickname ?? owner?.GlobalName) ?? owner?.Username) ?? "????";
            bool hideScalpelInfo = card.CustomImageDate < _hiddeScalpelBeforeDate;

            return new EmbedBuilder
            {
                ImageUrl = imageUrl,
                Color = EMType.Info.Color(),
                Footer = new EmbedFooterBuilder
                {
                    Text = $"Należy do: {ownerString}"
                },
                Description = $"{card.GetDesc(hideScalpelInfo, _tags, _time)}{imgUrls}".TrimToLength(2500)
            }.Build();
        }

        public const string InactiveSection = "⚠️ **Nieaktywni:**";

        // inactive players go to their own section instead of a mark on every row, so each row is one markdown element
        public async Task<List<string>> GetWhoWantsCardsStringAsync(List<GameDeck> wishlists, bool showNames, SocketGuild guild)
        {
            var now = _time.Now();
            var ordered = wishlists.Where(x => x.IsUserActive(now)).Concat(wishlists.Where(x => !x.IsUserActive(now))).ToList();

            var lines = new List<string>();
            var inactiveStarted = false;
            for (int i = 0; i < ordered.Count; i++)
            {
                var deck = ordered[i];
                if (!inactiveStarted && !deck.IsUserActive(now))
                {
                    lines.Add(InactiveSection);
                    inactiveStarted = true;
                }

                var name = showNames ? await GetUserNameInfoAsync(deck, guild) : $"<@{deck.Id}>";
                lines.Add($"{i + 1}: {name}");
            }

            return lines;
        }

        private async Task<string> GetUserNameInfoAsync(GameDeck deck, SocketGuild guild)
        {
            return (deck.User.Shinden == 0 || deck.User.Id == 1)
            ? (guild.GetUser(deck.UserId) ?? _client.GetUser(deck.UserId) ?? await _client.GetUserAsync(deck.UserId)).GetUserNickInGuild()
            : $"[{(guild.GetUser(deck.UserId) ?? _client.GetUser(deck.UserId) ?? await _client.GetUserAsync(deck.UserId)).GetUserNickInGuild()}]({deck.User.GetAlterProfileUrl()})";
        }

        public Embed GetShopView(ItemWithCost[] items, string name = "Sklepik", string currency = "TC")
        {
            string embedString = "";
            for (int i = 0; i < items.Length; i++)
                embedString += $"**[{i + 1}]** _{items[i].Item.Name}_ - {items[i].Cost} {currency}\n";

            return new EmbedBuilder
            {
                Color = EMType.Info.Color(),
                Description = $"**{name}**:\n\n{embedString}".TrimToLength()
            }.Build();
        }

        public Embed GetItemShopInfo(ItemWithCost item)
        {
            return new EmbedBuilder
            {
                Color = EMType.Info.Color(),
                Description = $"**{item.Item.Name}**\n_{item.Item.Type.Desc()}_",
            }.Build();
        }

        public async Task<IEnumerable<Embed>> GetContentOfWishlistAsync(List<ulong> cardsId, List<ulong> charactersId, List<ulong> titlesId, bool tldr)
        {
            var contentTable = new List<string>();
            foreach (var chunk in cardsId.SplitList(200))
                contentTable.Add($"**Karty:** {string.Join(", ", chunk)}");

            var characterInfos = await BoundedParallel.SelectAsync(charactersId, BoundedParallel.ShindenLookups, id => _shinden.GetCharacterInfoAsync(id));
            var titleInfos = await BoundedParallel.SelectAsync(titlesId, BoundedParallel.ShindenLookups, id => _shinden.GetInfoFromTitleAsync(id));

            foreach (var (character, charInfo) in charactersId.Zip(characterInfos))
            {
                if (charInfo != null)
                {
                    if (tldr) contentTable.Add($"P[{charInfo.Id}] {charInfo} {charInfo.CharacterUrl}");
                    else contentTable.Add($"**P[{charInfo.Id}]** [{charInfo}]({charInfo.CharacterUrl})");
                }
                else
                {
                    contentTable.Add($"**P[{character}]** ????");
                }
            }

            foreach (var (title, titleInfo) in titlesId.Zip(titleInfos))
            {
                if (titleInfo != null)
                {
                    var url = "https://shinden.pl/";
                    if (titleInfo is IAnimeTitleInfo ai) url = ai.AnimeUrl;
                    else if (titleInfo is IMangaTitleInfo mi) url = mi.MangaUrl;

                    if (tldr) contentTable.Add($"T[{titleInfo.Id}] {titleInfo} {url}");
                    else contentTable.Add($"**T[{titleInfo.Id}]** [{titleInfo}]({url})");
                }
                else
                {
                    contentTable.Add($"**T[{title}]** ????");
                }
            }

            return DiscordLimits.Paginate(contentTable).Select(page => new EmbedBuilder()
            {
                Color = EMType.Info.Color(),
                Description = string.Join("\n", page)
            }.Build()).ToList();
        }

        public async Task<IEnumerable<Card>> GetCardsFromWishlistAsync(List<ulong> cardsId, List<ulong> charactersId, List<ulong> titlesId, Database.DatabaseContext db, ICollection<ulong> ownedCharacters)
        {
            var cards = new List<Card>();
            if (cardsId != null)
            {
                var cds = await db.Cards.Include(x => x.Tags).Where(x => cardsId.Any(c => c == x.Id))
                    .Include(x => x.GameDeck).ThenInclude(x => x.User).AsNoTracking().ToListAsync();
                cards.AddRange(cds);
            }

            var characters = new List<ulong>();
            if (charactersId != null)
                characters.AddRange(charactersId);

            if (titlesId != null)
            {
                var charactersInTitles = new List<ulong>();
                foreach (var charsFromTitle in await BoundedParallel.SelectAsync(titlesId, BoundedParallel.ShindenLookups, id => _shinden.GetCharactersFromTitleAsync(id)))
                {
                    if (charsFromTitle != null && charsFromTitle.Count > 0)
                    {
                        charactersInTitles.AddRange(charsFromTitle.Where(x => x.CharacterId.HasValue).Select(x => x.CharacterId.Value));
                    }
                }
                characters.AddRange(charactersInTitles.Where(c => !ownedCharacters.Contains(c)));
            }

            if (characters.Count > 0)
            {
                characters = characters.Distinct().ToList();
                var cads = await db.Cards.Include(x => x.Tags).Where(x => characters.Any(c => c == x.Character))
                    .Include(x => x.GameDeck).ThenInclude(x => x.User).AsNoTracking().ToListAsync();
                cards.AddRange(cads);
            }

            return cards.Distinct().ToList();
        }

        // The wishlist view: filters run in the query and each owner's deck with its user is loaded once and shared by
        // that owner's cards, instead of a copy per card (the API keeps GetCardsFromWishlistAsync and its output).
        public async Task<List<Card>> GetWishlistCardsAsync(Database.DatabaseContext db, User owner, List<ulong> cardsId, List<ulong> charactersId,
            List<ulong> titlesId, ulong onlyDeckId, bool hideFavs, bool hideBlocked, bool hideInactive)
        {
            var characters = new List<ulong>(charactersId ?? new List<ulong>());
            if (titlesId != null && titlesId.Count > 0)
            {
                var owned = await db.GetOwnedCharactersAsync(owner.Id);
                foreach (var charsFromTitle in await BoundedParallel.SelectAsync(titlesId, BoundedParallel.ShindenLookups, id => _shinden.GetCharactersFromTitleAsync(id)))
                {
                    if (charsFromTitle != null)
                        characters.AddRange(charsFromTitle.Where(x => x.CharacterId.HasValue && !owned.Contains(x.CharacterId.Value)).Select(x => x.CharacterId.Value));
                }
            }

            var favId = _tags.GetTagId(TagType.Favorite);
            IQueryable<Card> Filter(IQueryable<Card> query)
            {
                query = onlyDeckId != 0 ? query.Where(x => x.GameDeckId == onlyDeckId) : query.Where(x => x.GameDeckId != owner.Id);
                if (hideFavs)
                    query = query.Where(x => !x.Tags.Any(t => t.Id == favId));
                if (hideBlocked)
                    query = query.Where(x => x.IsTradable);
                return query.Include(x => x.Tags).AsNoTracking().AsSplitQuery();
            }

            // id order like the old single query; sorted here because SQLite cannot order by ulong
            var cards = new List<Card>();
            if (cardsId != null && cardsId.Count > 0)
                cards.AddRange((await Filter(db.Cards.AsQueryable().Where(x => cardsId.Contains(x.Id))).ToListAsync()).OrderBy(x => x.Id));

            if (characters.Count > 0)
            {
                characters = characters.Distinct().ToList();
                cards.AddRange((await Filter(db.Cards.AsQueryable().Where(x => characters.Contains(x.Character))).ToListAsync()).OrderBy(x => x.Id));
            }

            // a card wished both by itself and by its character is listed once
            cards = cards.GroupBy(x => x.Id).Select(x => x.First()).ToList();

            var deckIds = cards.Select(x => x.GameDeckId).Distinct().ToList();
            var decks = await db.GameDecks.AsQueryable().Include(x => x.User).AsNoTracking().Where(x => deckIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id);
            foreach (var card in cards)
                card.GameDeck = decks.GetValueOrDefault(card.GameDeckId);

            var now = _time.Now();
            return cards.Where(x => x.GameDeck?.User != null && (!hideInactive || x.GameDeck.IsUserActive(now))).ToList();
        }

        // with collectedItems the drops are counted there and left out of the returned message
        public string EndExpedition(User user, Card card, bool showStats = false, Dictionary<string, int> collectedItems = null)
        {
            Dictionary<string, int> items = collectedItems ?? new Dictionary<string, int>();

            var duration = _expedition.GetLengthOfExpedition(user, card);
            if (duration.CalcTime < 0 || duration.RealTime < 0)
            {
                return "Coś poszło nie tak, wyprawa nie została zakończona.";
            }

            var multiplier = (duration.RealTime < 60) ? ((duration.RealTime < 30) ? 3d : 2d) : 1d;
            var reward = multiplier != 1 ? "Wyprawa? Chyba po bułki do sklepu.\n\n" : "";

            var karmaMod = 1d;
            var bonusFatigue = 0d;
            var allowItems = true;
            var totalExp = _expedition.GetExpFromExpedition(duration.CalcTime, card);
            var totalItemsCnt = _expedition.GetItemsCountFromExpedition(duration.CalcTime, card, user);
            var cardLost = false;

            if (CheckEventInExpedition(card.Expedition, duration))
            {
                var e = _events.RandomizeEvent(card.Expedition, duration);
                allowItems = _events.ExecuteEvent(e, user, card, ref reward);
                totalItemsCnt += _events.GetMoreItems(e);

                if (e == EventType.ChangeDere)
                {
                    if (card.Curse == CardCurse.DereBlockade)
                    {
                        reward += $"nic – zmianę zablokowała klątwa.\n";
                    }
                    else
                    {
                        card.Dere = RandomizeDere();
                        reward += $"{card.Dere}\n";

                        duration = _expedition.GetLengthOfExpedition(user, card);
                        totalExp = _expedition.GetExpFromExpedition(duration.CalcTime, card);
                        totalItemsCnt = _expedition.GetItemsCountFromExpedition(duration.CalcTime, card, user);
                    }
                }
                else if (e == EventType.LoseCard)
                {
                    karmaMod = 0.5;
                    cardLost = true;
                    user.StoreExpIfPossible(totalExp);
                    if (Fun.TakeATry(6d))
                    {
                        user.GameDeck.AddItem(ItemType.GiveTagSlot.ToItem());
                        reward += $"Mimo wszystko coś po sobie zostawiła!\n";
                    }
                }
                else if (e == EventType.Fight && !allowItems)
                {
                    allowItems = true;
                    totalItemsCnt /= 2;
                    totalExp /= 2;
                }
            }

            var karmaCost = _expedition.GetKarmaCostOfExpedition(duration.CalcTime, card, user) * karmaMod;
            var rawAffectionCost = _expedition.GetAffectionCostOfExpedition(duration.CalcTime, card, user);
            var affectionCost = rawAffectionCost * multiplier;

            if (duration.CalcTime <= 5)
            {
                bonusFatigue += 400;
                affectionCost += 50;
                totalItemsCnt = 0;
                karmaCost = 0;
                totalExp = 0;
            }

            if (card.Fatigue >= FatigueSecondPhase)
            {
                totalItemsCnt -= (int)(totalItemsCnt * 0.3);
                affectionCost *= 1.2;
                totalExp *= 0.6;
            }
            else if (card.Fatigue >= FatigueFirstPhase)
            {
                totalItemsCnt -= (int)(totalItemsCnt * 0.1);
                affectionCost *= 1.1;
                totalExp *= 0.9;
            }

            card.ExpCnt += totalExp;

            if (card.Curse == CardCurse.None && duration.RealTime > 45)
            {
                card.Curse = _expedition.GetPotentialCurse(card.Expedition);
                if (card.Curse != CardCurse.None)
                    reward += $"**Karta została spaczona!**\n\n";
            }

            var minAff = 0d;
            var karmaItem = 0d;
            var missingItems = 0;
            reward += cardLost
                ? "Zdobywa:\nDoświadczenie z wyprawy trafiło do skrzyni (jeśli było w niej miejsce).\n"
                : $"Zdobywa:\n+{totalExp:F} exp ({card.ExpCnt:F})\n";

            if (allowItems && totalItemsCnt > 0)
            {
                var affectionToReturn = _expedition.GetGuaranteedAffection(user, card, rawAffectionCost);
                while (affectionToReturn > 0)
                {
                    var newItem = _expedition.RandomizeItemFor(card.Expedition, Expedition.ItemDropType.Food);
                    karmaItem += newItem.Type.GetBaseKarmaChange();
                    var itemAff = newItem.GetBaseAffection();

                    minAff += itemAff;
                    affectionToReturn -= itemAff;

                    user.GameDeck.AddItem(newItem);

                    if (totalItemsCnt > 0)
                        totalItemsCnt--;
                    else
                        missingItems++;

                    if (!items.ContainsKey(newItem.Name))
                        items.Add(newItem.Name, 0);

                    ++items[newItem.Name];
                }

                for (int i = 0; i < totalItemsCnt; i++)
                {
                    var dropType = _expedition.RandomizeItemDropTypeFor(card.Expedition);
                    if (dropType == Expedition.ItemDropType.None)
                        continue;

                    var newItem = _expedition.RandomizeItemFor(card.Expedition, dropType);
                    if (newItem.Type == ItemType.NotAnItem)
                        continue;

                    minAff += newItem.GetBaseAffection();
                    karmaItem += newItem.Type.GetBaseKarmaChange();

                    user.GameDeck.AddItem(newItem);

                    if (!items.ContainsKey(newItem.Name))
                        items.Add(newItem.Name, 0);

                    ++items[newItem.Name];
                }
            }

            if (collectedItems == null)
                reward += string.Join("\n", items.Select(x => $"+{x.Key} x{x.Value}"));

            var fatigue = _expedition.GetFatigueFromExpedition(duration.RealTime, card);

            card.DecAffectionOnExpeditionBy(ref affectionCost);
            if (showStats)
            {
                reward += $"\n\nRT: {duration.CalcTime:F} E: {totalExp:F} AI: {minAff:F} A: {affectionCost:F} K: {karmaCost:F} KI: {karmaItem:F} MI: {totalItemsCnt} LI: {missingItems} F: {fatigue:F}";
            }
            card.Expedition = CardExpedition.None;
            card.ExpeditionEndDate = _time.Now();
            user.GameDeck.Karma -= karmaCost;
            card.Fatigue += fatigue + bonusFatigue;

            return reward;
        }

        private bool CheckEventInExpedition(CardExpedition expedition, (double CalcTime, double RealTime) duration)
        {
            if (duration.CalcTime <= 3)
                return false;

            switch (expedition)
            {
                case CardExpedition.NormalItemWithExp:
                    return Fun.TakeATry(10d);

                case CardExpedition.ExtremeItemWithExp:
                    if (duration.CalcTime > 72 || duration.RealTime > 228)
                        return true;
                    return Fun.TakeATry(80d);

                case CardExpedition.LightItemWithExp:
                case CardExpedition.DarkItemWithExp:
                    return Fun.TakeATry(10d);

                case CardExpedition.DarkItems:
                case CardExpedition.LightItems:
                case CardExpedition.LightExp:
                case CardExpedition.DarkExp:
                    return Fun.TakeATry(20d);

                case CardExpedition.UltimateMedium:
                    return Fun.TakeATry(15d);

                case CardExpedition.UltimateHard:
                    return Fun.TakeATry(40d);

                case CardExpedition.UltimateHardcore:
                    return Fun.TakeATry(65d);

                default:
                case CardExpedition.UltimateEasy:
                    return false;
            }
        }

        public List<string> GetItemChancesFromExpedition(CardExpedition expedition)
        {
            return _expedition.GetChancesFromExpedition(expedition);
        }

        public string GetEventChancesFromExpedition(CardExpedition expedition)
        {
            return _events.GetChancesFromExpedition(expedition);
        }

        public ExecutionResult DestroyOrReleaseCards(User user, ulong[] ids, bool release = false, ulong tagId = 0)
        {
            var cardsForDiscarding = ids.IsNullOrEmpty() ? user.GetCardsByTag(tagId).ToList() : user.GetCards(ids).ToList();
            if (cardsForDiscarding.IsNullOrEmpty())
                return ExecutionResult.FromError(ids.IsNullOrEmpty() ? "nie masz kart oznaczonych jako kosz." : "nie posiadasz takich kart.");

            var realDiscardedCount = 0;
            var ignored = new List<Card>();
            foreach (var card in cardsForDiscarding)
            {
                _ = card.RecoverFatigue(_time);
                if (card.IsProtectedFromDiscarding(_tags))
                {
                    ignored.Add(card);
                    continue;
                }

                realDiscardedCount++;
                card.DestroyOrRelease(user, release);

                user.GameDeck.Cards.Remove(card);
                DeleteCardImageIfExist(card, false);
            }

            string actionStr = release ? "uwolni" : "zniszczy";
            string lettery = ignored.Count > 1 ? "" : "y";

            if (ignored.Count == cardsForDiscarding.Count)
                return ExecutionResult.FromError($"nie udało się {actionStr}ć żadnej karty – {CardExtension.ProtectedFromDiscardingInfo}.");

            var response = new StringBuilder().Append($"{actionStr}ł ");
            response.Append(realDiscardedCount > 1 ? Polish.Count(realDiscardedCount, "kartę", "karty", "kart") : $"kartę: {cardsForDiscarding.Where(x => !ignored.Any(c => c.Id == x.Id)).First().GetString(false, false, true)}");

            if (ignored.Any())
                response.Append($"\n\n ❗ Nie udało się {actionStr}ć {ignored.Count} kart{lettery}!");

            return ExecutionResult.FromSuccess(response.ToString());
        }

        public async Task<ExecutionResult> UseItemAsync(User user, string userName, int itemNumber, ulong wid, string detail, bool itemToExp = false, string att = "")
        {
            var itemList = user.GetAllItems().ToList();
            if (itemList.IsNullOrEmpty())
                return ExecutionResult.FromError("nie masz żadnych przedmiotów.");

            if (itemNumber <= 0 || itemNumber > itemList.Count)
                return ExecutionResult.FromError($"nie masz przedmiotu o numerze {itemNumber}.");

            var item = itemList[itemNumber - 1];
            if (item.Type.RequireImage() && detail == "1")
                detail = att;

            var parsedCount = int.TryParse(detail, out var itemCnt);
            if (!parsedCount || itemCnt < 1 || item.Type.ShouldForceSingleUseOnCheck())
                itemCnt = 1;

            if (parsedCount && item.Type == ItemType.DereReRoll)
                detail = null;

            if (item.Count < itemCnt)
                return ExecutionResult.FromError("nie posiadasz tylu sztuk tego przedmiotu.");

            if (!item.Type.CanBeUsedWithNormalUseCommand())
                return ExecutionResult.FromError("tego przedmiotu nie można użyć za pomocą komendy `użyj`.");

            if (itemCnt != 1 && !item.Type.CanUseMoreThanOne(itemToExp))
                return ExecutionResult.FromError("możesz użyć tylko jednego przedmiotu tego typu naraz!");

            var res = wid == 0 ? UseItem(item, user, itemCnt, itemToExp) : await UseItemOnCardAsync(item, user, userName, itemCnt, wid, detail);
            if (res.IsOk())
            {
                var mission = user.TimeStatuses.FirstOrDefault(x => x.Type == Database.Models.StatusType.DUsedItems);
                if (mission == null)
                {
                    mission = Database.Models.StatusType.DUsedItems.NewTimeStatus();
                    user.TimeStatuses.Add(mission);
                }
                mission.Count(_time.Now(), itemCnt);

                if (item.Count <= 0)
                    user.GameDeck.Items.Remove(item);
            }
            return res;
        }

        public static string PartPointsAdded(Figure figure, double added)
            => $"Dodano {FigureExtension.ConstructionPointsText(added)} konstrukcji do części {figure.FocusedPart.ToName()} "
                + $"({figure.PartExp:0.##} / {figure.ConstructionPointsToInstall(figure.SkeletonQuality)}).";

        private ExecutionResult UseItem(Item item, User user, int itemCnt, bool itemToExp)
        {
            if (!item.Type.CanUseWithoutCard(itemToExp))
                return ExecutionResult.FromError("nie można użyć przedmiotu bez karty.");

            var activeFigure = user.GameDeck.Figures.FirstOrDefault(x => x.IsFocus);
            if (activeFigure == null && item.Type.IsFigureNeededToUse())
                return ExecutionResult.FromError("nie posiadasz aktywnej figurki!");

            var str = new StringBuilder().Append($"Użyto _{item.Name}_{((itemCnt > 1) ? $" x{itemCnt}" : "")}\n\n");
            switch (item.Type)
            {
                case ItemType.GiveTagSlot:
                    user.GameDeck.MaxNumberOfTags += itemCnt;
                    break;

                case ItemType.FigureHeadPart:
                case ItemType.FigureBodyPart:
                case ItemType.FigureClothesPart:
                case ItemType.FigureLeftArmPart:
                case ItemType.FigureLeftLegPart:
                case ItemType.FigureRightArmPart:
                case ItemType.FigureRightLegPart:
                case ItemType.FigureUniversalPart:
                    {
                        var itemPartType = item.Type.GetPartType();
                        var focused = activeFigure.FocusedPart;
                        if (focused != itemPartType && itemPartType != FigurePart.All)
                            return ExecutionResult.FromError($"to część typu {itemPartType.ToName()}, a wybrana jest {focused.ToName()}. Zmień wybór: `wybierz element {itemPartType.ToName().ToLower()}`.");

                        if (itemToExp)
                        {
                            var totalExp = item.ToExpForPart(activeFigure.SkeletonQuality) * itemCnt;
                            activeFigure.PartExp += totalExp;
                            str.Append(PartPointsAdded(activeFigure, totalExp));
                            break;
                        }

                        if (activeFigure.GetQualityOfFocusedPart() != Quality.Broken)
                            return ExecutionResult.FromError($"wybrana część figurki ({focused.ToName()}) jest już założona, wybierz inną: `wybierz element`.");

                        if (!activeFigure.CanAddPart(item))
                            return ExecutionResult.FromError($"część {item.Quality.ToName()} jest słabsza od szkieletu, potrzebna jakość co najmniej {activeFigure.SkeletonQuality.ToName()}.");

                        if (!activeFigure.HasEnoughPointsToAddPart(item))
                            return ExecutionResult.FromError($"aktywowana część ma za mało punktów konstrukcji ({activeFigure.PartExp:0} / {activeFigure.ConstructionPointsToInstall(item)}).");

                        if (!activeFigure.AddPart(item))
                            return ExecutionResult.FromError("coś poszło nie tak.");

                        var installed = activeFigure.InstalledPartsCount();
                        str.Append($"Założono **{item.Name}** na figurce {activeFigure.Name} ({installed}/7 części).");
                        str.Append(activeFigure.AllPartsInstalled() ? " Wszystkie części są założone!" : " Wybierz następną: `wybierz element`.");
                        break;
                    }

                case ItemType.FigureSkeleton:
                    if (itemToExp)
                    {
                        var expFromPart = item.ToExpForPart(activeFigure.SkeletonQuality) * itemCnt;
                        activeFigure.PartExp += expFromPart;
                        str.Append(PartPointsAdded(activeFigure, expFromPart));
                        break;
                    }
                    return ExecutionResult.FromError("nie możesz użyć szkieletu bez karty, chyba że chcesz przerobić go na exp.");

                default:
                    return ExecutionResult.FromError($"tego przedmiotu ({item.Name}) nie powinno tutaj być!");
            }

            str.Append(item.Type.Info());
            item.Count -= itemCnt;

            return ExecutionResult.FromSuccess(str.ToString());
        }

        private async Task<ExecutionResult> UseItemOnCardAsync(Item item, User user, string userName, int itemCnt, ulong wid, string detail)
        {
             if (!item.Type.CanUseWithCard())
                return ExecutionResult.FromError("nie można użyć przedmiotu z kartą.");

            var card = user.GetCard(wid);
            if (card == null)
                return ExecutionResult.FromError("nie posiadasz takiej karty!");

            if (card.Expedition != CardExpedition.None)
                return ExecutionResult.FromError("ta karta jest na wyprawie!");

            switch (item.Type)
            {
                case ItemType.FigureSkeleton:
                case ItemType.CardParamsReRoll:
                case ItemType.IncreaseUpgradeCnt:
                case ItemType.BetterIncreaseUpgradeCnt:
                case ItemType.BloodOfYourWaifu:
                    if (card.FromFigure)
                        return ExecutionResult.FromError("tego przedmiotu nie można użyć na tej karcie.");
                    break;

                case ItemType.IncreaseUltimateAttack:
                case ItemType.IncreaseUltimateDefence:
                case ItemType.IncreaseUltimateHealth:
                case ItemType.IncreaseUltimateHealthBig:
                case ItemType.IncreaseUltimateAll:
                case ItemType.IncreaseUltimateAllBig:
                    var res = card.CanUpgradePower((long)itemCnt * item.Type.UltimatePowerPoints());
                    if (res.Status == ExecutionResult.EStatus.Error)
                        return res;

                    var useful = card.UsefulUltimatePills(item.Type);
                    if (useful == 0)
                        return ExecutionResult.FromError(item.Type.UltimateStatAtLimit());
                    if (useful < itemCnt)
                        return ExecutionResult.FromError($"tej karcie wystarczy już {Polish.Count(useful, "pigułka", "pigułki", "pigułek")}, kolejne by się zmarnowały.");
                    break;

                case ItemType.IncreasePrecision:
                    var usefulGlasses = card.UsefulPrecisionItems();
                    if (usefulGlasses == 0)
                        return ExecutionResult.FromError($"precyzja tej karty jest już maksymalna ({card.GetMaxCritChance():0.#}%).");
                    if (usefulGlasses < itemCnt)
                        return ExecutionResult.FromError($"tej karcie wystarczy już {Polish.Count(usefulGlasses, "para okularów", "pary okularów", "par okularów")}, kolejne by się zmarnowały.");
                    break;

                default:
                    break;
            }

            var consumeItem = true;
            var embedColor = EMType.Bot;
            UserActivityBuilder activity = null;
            var textRelation = card.GetAffectionString();
            double karmaChange = item.Type.GetBaseKarmaChange() * itemCnt;
            double affectionInc = item.Type.GetBaseAffection() * itemCnt;
            var expMod = card.Curse == CardCurse.LoweredExperience ? 0.2 : (card.FromFigure ? 0.3 : 1);
            double? expAdded = null;
            var str = new StringBuilder().Append($"Użyto _{item.Name}_{((itemCnt > 1) ? $" x{itemCnt}" : "")} na {card.GetString(false, false, true)}\n\n");

            switch (item.Type)
            {
                case ItemType.AffectionRecoveryBig:
                case ItemType.AffectionRecoveryGreat:
                case ItemType.AffectionRecoveryNormal:
                case ItemType.AffectionRecoverySmall:
                    if (card.Curse == CardCurse.FoodBlockade)
                        return ExecutionResult.FromError("karta nie wie, co ma z tym zrobić!");
                    break;

                case ItemType.CheckAffection:
                    break;

                case ItemType.CheckCurse:
                    if (card.Curse == CardCurse.None)
                        return ExecutionResult.FromError("karta nie wie, co ma z tym zrobić!");
                    break;

                case ItemType.IncreaseExpBig:
                    expAdded = 5d * itemCnt * expMod;
                    card.ExpCnt += expAdded.Value;
                    break;

                case ItemType.IncreaseExpSmall:
                    expAdded = 1.5 * itemCnt * expMod;
                    card.ExpCnt += expAdded.Value;
                    break;

                case ItemType.ResetCardValue:
                    card.MarketValue = 1;
                    break;

                case ItemType.CardParamsReRoll:
                    card.Attack = RandomizeAttack(card.Rarity);
                    card.Defence = RandomizeDefence(card.Rarity);
                    break;

                case ItemType.IncreaseUltimateAttack:
                    card.AttackBonus += itemCnt * 5;
                    break;

                case ItemType.IncreaseUltimateDefence:
                    card.DefenceBonus += itemCnt * 3;
                    break;

                case ItemType.IncreaseUltimateHealth:
                    card.HealthBonus += itemCnt * 5;
                    break;

                case ItemType.IncreaseUltimateHealthBig:
                    card.HealthBonus += itemCnt * ItemExtension.EmeraldPillHealth;
                    break;

                case ItemType.IncreaseUltimateAll:
                    card.AttackBonus += itemCnt * 4;
                    card.HealthBonus += itemCnt * 4;
                    card.DefenceBonus += itemCnt * 4;
                    break;

                case ItemType.IncreaseUltimateAllBig:
                    card.AttackBonus += itemCnt * ItemExtension.AllPillStat;
                    card.HealthBonus += itemCnt * ItemExtension.OnyxPillHealth;
                    card.DefenceBonus += itemCnt * ItemExtension.AllPillStat;
                    break;

                case ItemType.IncreasePrecision:
                    card.AddCritChance(itemCnt);
                    break;

                case ItemType.ChangeStarType:
                    if (StarStyle.Full.TryParse(detail, out var newStyle))
                    {
                        card.StarStyle = newStyle;
                        break;
                    }
                    return ExecutionResult.FromError("Nie rozpoznano typu gwiazdki! Dostępne: `pelna`, `pusta`.");

                case ItemType.ChangeBorderVariant:
                    if (int.TryParse(detail, out var variant))
                    {
                        if (card.GetCardVariantsCount() < variant || variant < 0)
                            return ExecutionResult.FromError("Nie można na tej ramce ustawić takiego wyglądu!");

                        if (card.BorderVariant == variant)
                            return ExecutionResult.FromError("Już taki wygląd ramki jest ustawiony!");

                        card.BorderVariant = variant;
                        break;
                    }
                    return ExecutionResult.FromError("Nie rozpoznano wyglądu ramki!");

                case ItemType.ChangeCardImage:
                    var charIf = await _shinden.GetCharacterInfoAsync(card.Character);
                    if (charIf == null)
                        return ExecutionResult.FromError("Nie odnaleziono postaci na Shindenie!");

                    int tidx = 0;
                    var urls = charIf.Pictures.GetPicList();
                    // only a preview: an error result keeps the item unused and does not count toward the daily mission
                    if (string.Equals(detail, "lista", StringComparison.CurrentCultureIgnoreCase))
                        return ExecutionResult.FromError(urls.Count == 0 ? "Ta postać nie ma obrazków na Shindenie."
                            : "Obrazki:\n" + Moderator.JoinWithinLimit(urls.Select(x => $"{++tidx}: {x}").ToList(), 3000, "\n"), EMType.Info);

                    if (!int.TryParse(detail, out var urlIdx) || urlIdx <= 0 || urlIdx > urls.Count)
                        return ExecutionResult.FromError("Nie odnaleziono obrazka!");

                    var turl = urls[urlIdx - 1];
                    if (card.GetImage() == turl)
                        return ExecutionResult.FromError("Taki obrazek jest już ustawiony!");

                    card.CustomImage = turl;
                    break;

                case ItemType.SetCustomAnimatedImage:
                case ItemType.SetCustomImage:
                    var imgCheck = await _img.CheckImageUrlAsync(detail);
                    if (imgCheck.IsError())
                        return ExecutionResult.From(imgCheck);

                    if (card.Image is null && !card.FromFigure && !card.Unique)
                        return ExecutionResult.FromError("Aby ustawić własny obrazek, karta musi posiadać wcześniej ustawiony główny (na stronie)!");

                    if (card.FromFigure && !_imgExtWithAlpha.Any(x => x.Equals(imgCheck.Extension, StringComparison.CurrentCultureIgnoreCase)))
                        return ExecutionResult.FromError("Format obrazka nie pozwala na przeźroczystość, która jest wymagana do kart ultimate!");

                    bool isAnim = item.Type == ItemType.SetCustomAnimatedImage;
                    bool isOmega = card.Quality == Quality.Omega;
                    try
                    {
                        _ = await _img.SaveCardImageFromUrlAsync(imgCheck.Url, card, isAnim);
                    }
                    catch (Exception ex)
                    {
                        if (ImageProcessing.IsOutOfMemory(ex))
                        {
                            _logger.LogError(MemoryReport.ImageOutOfMemory($"saving the picture of card {card.Id}"));
                            return ExecutionResult.FromError("Nie udało się zapisać obrazka, bo bot ma teraz za mało pamięci na obrazki. Spróbuj ponownie za chwilę.");
                        }
                        return ExecutionResult.FromError(CardImageSaveError(card, isAnim));
                    }
                    card.IsAnimatedImage = isAnim;
                    card.CustomImageDate = _time.Now();
                    consumeItem = (isAnim && !isOmega) || !card.FromFigure;
                    activity = new UserActivityBuilder(_time).WithUser(user).WithCard(card).WithType(Database.Models.ActivityType.UsedScalpel);
                    break;

                case ItemType.SetCustomBorder:
                    var imgCheck2 = await _img.CheckImageUrlAsync(detail);
                    if (imgCheck2.IsError())
                        return ExecutionResult.From(imgCheck2);

                    if (card.Image is null)
                        return ExecutionResult.FromError("Aby ustawić ramkę, karta musi posiadać wcześniej ustawiony obrazek na stronie!");

                    try
                    {
                        _ = await _img.SaveCardBorderImageFromUrlAsync(imgCheck2.Url, card);
                    }
                    catch (Exception)
                    {
                        return ExecutionResult.FromError("Nie udało się zapisać obrazka ramki! Upewnij się, że nie jest zbyt duży i ma poprawny format.");
                    }
                    break;

                case ItemType.BloodOfYourWaifu:
                    if (card.Curse == CardCurse.BloodBlockade)
                        return ExecutionResult.FromError("na tej karcie ciąży klątwa!");

                    if (card.Dere == Dere.Yami || card.Dere == Dere.Yato)
                    {
                        if (card.AttackBonus >= 1000)
                            return ExecutionResult.FromError("nie możesz bardziej ulepszyć tej karty!");

                        affectionInc = 1.2 * itemCnt;
                        karmaChange = 0.1 * itemCnt;
                        card.AttackBonus += 2 * itemCnt;
                        if (card.AttackBonus > 1000)
                        {
                            card.AttackBonus = 1000;
                        }
                        card.RateNegative += 1;
                        str.Append($"Zwiększyła się siła karty!");
                        break;
                    }

                    if (card.Dere == Dere.Raito)
                    {
                        if (card.Curse == CardCurse.None)
                        {
                            itemCnt = 1;
                            affectionInc = -7.2;
                            karmaChange = -1.2;
                            card.Curse = CardCurse.LoweredStats;
                            str.Append($"Karta została spaczona!");
                        }
                        else
                        {
                            return ExecutionResult.FromError("Karta już jest spaczona!");
                        }
                        break;
                    }

                    if (card.CanGiveBloodOrUpgradeToSSS())
                    {
                        if (card.Rarity == Rarity.SSS)
                            return ExecutionResult.FromError("karty **SSS** nie można już ulepszyć!");

                        karmaChange = 0.2 * itemCnt;
                        affectionInc = 0.8 * itemCnt;
                        card.UpgradesCnt += 2 * itemCnt;
                        str.Append($"Zwiększono liczbę ulepszeń do {card.UpgradesCnt}!");
                        break;
                    }

                    if (card.CanGiveRing())
                    {
                        affectionInc = 0.6 * itemCnt;
                        karmaChange = 0.1 * itemCnt;
                        str.Append("Bardzo powiększyła się relacja z kartą!");
                        break;
                    }

                    affectionInc = -5 * itemCnt;
                    karmaChange = -0.01 * itemCnt;
                    embedColor = EMType.Error;
                    str.Append($"Karta się przeraziła!");
                    break;

                case ItemType.BetterIncreaseUpgradeCnt:
                    if (card.Curse == CardCurse.BloodBlockade)
                        return ExecutionResult.FromError("na tej karcie ciąży klątwa!");

                    if (card.Dere == Dere.Raito || card.Dere == Dere.Yato)
                    {
                        if (card.AttackBonus >= 1000)
                            return ExecutionResult.FromError("nie możesz bardziej ulepszyć tej karty!");

                        affectionInc = 1.2 * itemCnt;
                        karmaChange = 0.1 * itemCnt;
                        card.AttackBonus += 2 * itemCnt;
                        if (card.AttackBonus > 1000)
                        {
                            card.AttackBonus = 1000;
                        }
                        card.RatePositive += 1;
                        str.Append($"Zwiększyła się siła karty!");
                        break;
                    }

                    if (card.Dere == Dere.Yami)
                    {
                        if (card.Curse == CardCurse.None)
                        {
                            itemCnt = 1;
                            affectionInc = -7.2;
                            karmaChange = -1.2;
                            card.Curse = CardCurse.LoweredStats;
                            str.Append($"Karta została spaczona!");
                        }
                        else
                        {
                            return ExecutionResult.FromError("Karta już jest spaczona!");
                        }
                        break;
                    }

                    if (card.CanGiveBloodOrUpgradeToSSS())
                    {
                        if (card.Rarity == Rarity.SSS)
                            return ExecutionResult.FromError("karty **SSS** nie można już ulepszyć!");

                        karmaChange = 0.2 * itemCnt;
                        affectionInc = 0.8 * itemCnt;
                        card.UpgradesCnt += 2 * itemCnt;
                        str.Append($"Zwiększono liczbę ulepszeń do {card.UpgradesCnt}!");
                        break;
                    }

                    if (card.CanGiveRing())
                    {
                        affectionInc = 0.6 * itemCnt;
                        karmaChange = 0.1 * itemCnt;
                        str.Append("Bardzo powiększyła się relacja z kartą!");
                        break;
                    }

                    affectionInc = -5 * itemCnt;
                    karmaChange = -0.01 * itemCnt;
                    embedColor = EMType.Error;
                    str.Append($"Karta się przeraziła!");
                    break;

                case ItemType.IncreaseUpgradeCnt:
                    if (!card.CanGiveRing())
                        return ExecutionResult.FromError("karta musi mieć min. poziom relacji: *Miłość*.");

                    if (card.Rarity == Rarity.SSS)
                        return ExecutionResult.FromError("karty **SSS** nie można już ulepszyć!");

                    if (card.UpgradesCnt + itemCnt > 5)
                        return ExecutionResult.FromError("nie można mieć więcej niż pięć ulepszeń dostępnych na karcie.");

                    card.UpgradesCnt += itemCnt;
                    break;

                case ItemType.RemoveCurse:
                    if (card.Curse == CardCurse.None)
                        return ExecutionResult.FromError("karta nie wie, co ma z tym zrobić!");

                    card.Curse = CardCurse.None;
                    break;

                case ItemType.DereReRoll:
                    if (card.Curse == CardCurse.DereBlockade)
                        return ExecutionResult.FromError("na tej karcie ciąży klątwa!");

                    if (!string.IsNullOrEmpty(detail) && detail.Length > 1)
                    {
                        detail = detail[0].ToString().ToUpper() + detail[1..];
                    }

                    if (itemCnt == 1 && Enum.TryParse<Dere>(detail, out var targetDere))
                    {
                        if (targetDere == Dere.Yato || targetDere == Dere.Yami || targetDere == Dere.Raito)
                            return ExecutionResult.FromError("nie można wylosować charakteru Yami, Raito ani Yato!");

                        itemCnt = (int)RerollDereUntil(card, targetDere, item.Count, RandomizeDere);
                        karmaChange *= itemCnt;
                        affectionInc *= itemCnt;
                        var used = Polish.Count(itemCnt, "przedmiot", "przedmioty", "przedmiotów");
                        str.Append(card.Dere == targetDere
                            ? $"Użyto {used}, by osiągnąć cel!\n"
                            : $"Użyto {used}, ale nie udało się wylosować charakteru {targetDere}.\n");
                    }
                    else
                    {
                        card.Dere = RandomizeDere();
                    }
                    break;

                case ItemType.FigureSkeleton:
                    if (card.Rarity != Rarity.SSS)
                        return ExecutionResult.FromError("karta musi być rangi **SSS**.");

                    var figure = item.ToFigure(card, _time.Now());
                    if (figure != null)
                    {
                        user.GameDeck.Figures.Add(figure);
                        user.GameDeck.Cards.Remove(card);
                        str.Append($"Rozpoczęto tworzenie figurki {card.Name} (szkielet {item.Quality.ToName()}). Nowa figurka nie jest aktywna, wybierz ją przez `figurki`.");
                        break;
                    }
                    return ExecutionResult.FromError("coś poszło nie tak.");

                default:
                    return ExecutionResult.FromError($"tego przedmiotu ({item.Name}) nie powinno tutaj być!");
            }

            DeleteCardImageIfExist(card);

            str.Append(item.Type.Info(card));
            if (expAdded.HasValue)
                str.Append($"\n+{expAdded:0.##} exp (obecnie {card.ExpCnt:0.##} / {card.ExpToUpgrade():0.##})");

            if (card.Character == user.GameDeck.Waifu)
                affectionInc *= 1.15;

            var charInfo = await _shinden.GetCharacterInfoAsync(card.Character);
            if (charInfo != null)
            {
                if (charInfo?.Points != null)
                {
                    if (charInfo.Points.Any(x => x.Name.Equals(userName)))
                        affectionInc *= 1.1;
                }
            }

            if (card.Dere == Dere.Tsundere)
                affectionInc *= 1.25;

            if (consumeItem)
                item.Count -= itemCnt;

            if (card.Curse == CardCurse.InvertedItems)
            {
                affectionInc = -affectionInc;
                karmaChange = -karmaChange;
            }

            if (card.Dere == Dere.Kamidere)
                karmaChange *= 1.3;

            if (card.Dere == Dere.Yandere)
                karmaChange *= 0.6;

            user.GameDeck.Karma += karmaChange;
            card.Affection += affectionInc;

            _ = card.CalculateCardPower();

            if (textRelation != card.GetAffectionString())
                str.Append($"\nNowa relacja to *{card.GetAffectionString()}*.");

            return activity == null ? ExecutionResult.FromSuccess(str.ToString(), embedColor) : ExecutionResult.FromSuccessWithActivity(str.ToString(), activity, embedColor);
        }

        public async Task<ExecutionResult> CheckWishlistAndSendToDMAsync(Database.DatabaseContext db, IUser discordUser, User user,
            bool hideFavs = true, bool hideBlocked = true, bool hideNames = true, bool showShindenUrl = false, SocketGuild guild = null,
            bool showContentOnly = false, ulong filrerById = 0, bool ignoreTitles = false, bool tldr = false, bool hideInactive = false)
        {
            if (user == null)
                return ExecutionResult.FromError("ta osoba nie ma profilu bota.");

            if (discordUser.Id != user.Id && user.GameDeck.WishlistIsPrivate)
                return ExecutionResult.FromError("lista życzeń tej osoby jest prywatna!");

            if (user.GameDeck.Wishes.Count < 1)
                return ExecutionResult.FromError("ta osoba nie ma nic na liście życzeń.");

            var t = ignoreTitles ? new List<ulong>() : user.GameDeck.GetTitlesWishList();
            var p = user.GameDeck.GetCharactersWishList();
            var c = user.GameDeck.GetCardsWishList();

            if (showContentOnly)
            {
                var pages = (await GetContentOfWishlistAsync(c, p, t, tldr)).ToList();
                if (pages.Count == 0)
                    return ExecutionResult.FromError("na liście życzeń nie ma nic do pokazania.");

                return await _helper.SendEmbedsOnDMAsync(discordUser, pages, tldr);
            }

            var cards = await GetWishlistCardsAsync(db, user, c, p, t, filrerById, hideFavs, hideBlocked, hideInactive);
            if (cards.Count == 0)
                return ExecutionResult.FromError("nie odnaleziono kart.");

            return await _helper.SendEmbedsOnDMAsync(discordUser, await GetWaifuFromCharacterTitleSearchResultAsync(cards, hideNames, guild, showShindenUrl, tldr), tldr);
        }
    }
}