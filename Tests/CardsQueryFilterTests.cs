using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Sanakan.Api.Models;
using Sanakan.Database.Models;
using Xunit;

namespace Artifacts
{
    // the id tie-breaker follows the direction of the last sort key, so MySQL reads one index forwards or backwards
    public class CardsQueryFilterTests
    {
        public static IEnumerable<object[]> OrderTypes() => Enum.GetValues<OrderType>().Select(x => new object[] { x });

        [Theory]
        [MemberData(nameof(OrderTypes))]
        public void TieBreaker_HasTheDirectionOfTheLastKey(OrderType type)
        {
            var ordered = CardsQueryFilter.Use(type, new List<Card>().AsQueryable(), DateTime.Now);

            var tieBreaker = Assert.IsAssignableFrom<MethodCallExpression>(ordered.Expression);
            var lastKey = Assert.IsAssignableFrom<MethodCallExpression>(tieBreaker.Arguments[0]);
            Assert.Equal(lastKey.Method.Name.EndsWith("Descending"), tieBreaker.Method.Name.EndsWith("Descending"));
        }

        [Fact]
        public void DescendingSort_KeepsEqualValuesInDescendingIdOrder()
        {
            var cards = new[] { 1ul, 2ul, 3ul }.Select(id => new Card { Id = id, CardPower = 10 })
                .Append(new Card { Id = 4, CardPower = 20 }).AsQueryable();

            Assert.Equal(new ulong[] { 4, 3, 2, 1 }, CardsQueryFilter.Use(OrderType.CardPowerDes, cards, DateTime.Now).Select(x => x.Id));
            Assert.Equal(new ulong[] { 1, 2, 3, 4 }, CardsQueryFilter.Use(OrderType.CardPower, cards, DateTime.Now).Select(x => x.Id));
        }

        [Fact]
        public void MarketValueSort_OrdersByTheMarketValue()
        {
            var cards = new[] { (1ul, 2.5), (2ul, 0.1), (3ul, 6.0), (4ul, 0.1) }.Select(x => new Card { Id = x.Item1, MarketValue = x.Item2 }).AsQueryable();

            Assert.Equal(new ulong[] { 2, 4, 1, 3 }, CardsQueryFilter.Use(OrderType.MarketValue, cards, DateTime.Now).Select(x => x.Id));
            Assert.Equal(new ulong[] { 3, 1, 4, 2 }, CardsQueryFilter.Use(OrderType.MarketValueDes, cards, DateTime.Now).Select(x => x.Id));

            using var db = new ModelIndexTests.MySqlContext();
            var sql = CardsQueryFilter.Use(OrderType.MarketValueDes, db.Cards.AsQueryable(), DateTime.Now).Select(x => x.Id).Skip(0).Take(30).ToQueryString();
            Assert.Contains("ORDER BY `c`.`MarketValue` DESC, `c`.`Id` DESC", sql);
        }

        [Fact]
        public void RestartsSort_OrdersByTheRestartCount()
        {
            var cards = new[] { (1ul, 3), (2ul, 0), (3ul, 120), (4ul, 0) }.Select(x => new Card { Id = x.Item1, RestartCnt = x.Item2 }).AsQueryable();

            Assert.Equal(new ulong[] { 2, 4, 1, 3 }, CardsQueryFilter.Use(OrderType.Restarts, cards, DateTime.Now).Select(x => x.Id));
            Assert.Equal(new ulong[] { 3, 1, 4, 2 }, CardsQueryFilter.Use(OrderType.RestartsDes, cards, DateTime.Now).Select(x => x.Id));
        }

        [Theory]
        [InlineData(OrderType.Blocked)]
        [InlineData(OrderType.BlockedDes)]
        [InlineData(OrderType.Unique)]
        [InlineData(OrderType.UniqueDes)]
        public void FlagSorts_OrderLikeTheOldExpression(OrderType type)
        {
            var cards = Enumerable.Range(1, 8).Select(i => new Card { Id = (ulong)i, IsTradable = i % 3 == 0, Unique = i % 2 == 0 }).ToList();

            var expected = (type switch
            {
                OrderType.Blocked => cards.OrderBy(x => x.IsTradable ? 1 : 0).ThenBy(x => x.Id),
                OrderType.BlockedDes => cards.OrderByDescending(x => x.IsTradable ? 1 : 0).ThenByDescending(x => x.Id),
                OrderType.Unique => cards.OrderBy(x => x.Unique ? 1 : 0).ThenBy(x => x.Id),
                _ => cards.OrderByDescending(x => x.Unique ? 1 : 0).ThenByDescending(x => x.Id),
            }).Select(x => x.Id);

            Assert.Equal(expected, CardsQueryFilter.Use(type, cards.AsQueryable(), DateTime.Now).Select(x => x.Id));
        }

        [Fact]
        public void HasFilter_IsFalseOnlyForAPlainSort()
        {
            Assert.False(Sanakan.Api.Controllers.WaifuController.HasFilter(new CardsQueryFilter { OrderBy = OrderType.Name, IncludeTags = new List<TagIdPair>(), CardIds = new List<ulong>() }));
            Assert.True(Sanakan.Api.Controllers.WaifuController.HasFilter(new CardsQueryFilter { SearchText = "rem" }));
            Assert.True(Sanakan.Api.Controllers.WaifuController.HasFilter(new CardsQueryFilter { CardIds = new List<ulong> { 1 } }));
            Assert.True(Sanakan.Api.Controllers.WaifuController.HasFilter(new CardsQueryFilter { CharIds = new List<ulong> { 1 } }));
            Assert.True(Sanakan.Api.Controllers.WaifuController.HasFilter(new CardsQueryFilter { IncludeTags = new List<TagIdPair> { new TagIdPair { Id = 1 } } }));
            Assert.True(Sanakan.Api.Controllers.WaifuController.HasFilter(new CardsQueryFilter { ExcludeTags = new List<TagIdPair> { new TagIdPair { Id = 1 } } }));
        }

        // these sort by a value computed from several columns (or from the current time), so they sort every card
        private static readonly OrderType[] ComputedSorts =
        {
            OrderType.Health, OrderType.HealthDes, OrderType.Atack, OrderType.AtackDes, OrderType.Defence, OrderType.DefenceDes,
            OrderType.Fatigue, OrderType.FatigueDes, OrderType.CritChance, OrderType.CritChanceDes
        };

        // all cards sorted by a column are read from an index in its order, a new sort needs an index too
        [Theory]
        [MemberData(nameof(OrderTypes))]
        public void SortOfAllCards_HasAnIndexInItsOrder(OrderType type)
        {
            using var db = new ModelIndexTests.MySqlContext();
            var sql = CardsQueryFilter.Use(type, db.Cards.AsQueryable(), DateTime.Now).Select(x => x.Id).Skip(0).Take(30).ToQueryString();
            var orderBy = Regex.Match(sql, @"ORDER BY (.*)\r?\nLIMIT", RegexOptions.Singleline).Groups[1].Value.TrimEnd();
            var keys = orderBy.Split(", ").Select(x => Regex.Match(x, @"^`c`\.`(\w+)`( DESC)?$")).ToList();

            if (ComputedSorts.Contains(type))
            {
                Assert.Contains(keys, x => !x.Success);
                return;
            }

            Assert.All(keys, x => Assert.True(x.Success, orderBy));
            var columns = keys.Select(x => x.Groups[1].Value).ToList();
            var descending = keys.Select(x => x.Groups[2].Success).ToList();
            Assert.Equal("Id", columns[^1]);
            if (columns.Count == 1)
                return;

            var entity = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(Card));
            var table = StoreObjectIdentifier.Table("Cards", null);
            var matching = entity.GetIndexes().Where(index =>
            {
                var indexColumns = index.Properties.Select(p => p.GetColumnName(table)).ToList();
                // a secondary index ends with the ascending primary key
                var withKey = indexColumns.Last() == "Id" ? indexColumns : indexColumns.Append("Id").ToList();
                // no directions means ascending, an empty list descending
                var indexDescending = withKey.Select((_, i) => i < indexColumns.Count && index.IsDescending != null
                    && (index.IsDescending.Count == 0 || index.IsDescending[i])).ToList();
                if (!withKey.SequenceEqual(columns))
                    return false;
                // read forwards or backwards
                return indexDescending.SequenceEqual(descending) || indexDescending.SequenceEqual(descending.Select(x => !x));
            });
            Assert.NotEmpty(matching);
        }
    }
}
