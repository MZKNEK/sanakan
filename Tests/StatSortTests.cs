using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Sanakan.Api.Models;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Xunit;

namespace Artifacts
{
    // the card lists sort attack, defence and health by the numbers the card shows, not by an approximation
    public class StatSortTests
    {
        private static List<Card> RandomCards(int count)
        {
            var random = new Random(1234);
            return Enumerable.Range(1, count).Select(i => new Card
            {
                Id = (ulong)i,
                Attack = random.Next(0, 1000),
                Defence = random.Next(0, 100),
                Health = random.Next(1, 1000),
                AttackBonus = random.Next(0, 4) == 0 ? random.Next(0, 6000) : 0,
                DefenceBonus = random.Next(0, 4) == 0 ? random.Next(0, 6000) : 0,
                HealthBonus = random.Next(0, 4) == 0 ? random.Next(0, 60000) : 0,
                RestartCnt = random.Next(0, 3) switch { 0 => 0, 1 => random.Next(0, 120), _ => random.Next(0, 1500) },
                Affection = random.NextDouble() * 200 - 60,
                FromFigure = random.Next(0, 3) == 0,
                Curse = random.Next(0, 6) == 0 ? CardCurse.LoweredStats : CardCurse.None,
            }).ToList();
        }

        [Fact]
        public void SortValues_EqualTheShownStats()
        {
            var cards = RandomCards(5000);
            var attack = CardsQueryFilter.AttackShown.Compile();
            var defence = CardsQueryFilter.DefenceShown.Compile();
            var health = CardsQueryFilter.HealthShown.Compile();

            Assert.All(cards, x =>
            {
                Assert.Equal(x.GetAttackWithBonus(), attack(x));
                Assert.Equal(x.GetDefenceWithBonus(), defence(x));
                Assert.Equal(x.GetHealthWithPenalty(), health(x));
            });
        }

        [Theory]
        [InlineData(OrderType.Atack)]
        [InlineData(OrderType.AtackDes)]
        [InlineData(OrderType.Defence)]
        [InlineData(OrderType.DefenceDes)]
        [InlineData(OrderType.Health)]
        [InlineData(OrderType.HealthDes)]
        public void StatSorts_FollowTheShownStats(OrderType type)
        {
            var sorted = CardsQueryFilter.Use(type, RandomCards(2000).AsQueryable(), DateTime.Now).ToList();

            Func<Card, int> shown = type switch
            {
                OrderType.Atack or OrderType.AtackDes => x => x.GetAttackWithBonus(),
                OrderType.Defence or OrderType.DefenceDes => x => x.GetDefenceWithBonus(),
                _ => x => x.GetHealthWithPenalty(),
            };
            var values = sorted.Select(shown).ToList();
            var expected = type.ToString().EndsWith("Des") ? values.OrderByDescending(x => x) : values.OrderBy(x => x);
            Assert.Equal(expected, values);
        }

        [Theory]
        [InlineData(OrderType.CritChance)]
        [InlineData(OrderType.CritChanceDes)]
        public void CritChanceSorts_FollowTheShownCritChance(OrderType type)
        {
            var random = new Random(4321);
            var dere = Enum.GetValues<Dere>();
            var cards = Enumerable.Range(1, 2000).Select(i => new Card
            {
                Id = (ulong)i,
                CritChance = Math.Round(random.NextDouble() * 30, 1),
                Dere = dere[random.Next(dere.Length)],
            }).ToList();
            var shown = CardsQueryFilter.CritChanceShown.Compile();
            Assert.All(cards, x => Assert.Equal(x.GetCritChance(), shown(x)));

            var values = CardsQueryFilter.Use(type, cards.AsQueryable(), DateTime.Now).Select(x => x.GetCritChance()).ToList();
            var expected = type == OrderType.CritChanceDes ? values.OrderByDescending(x => x) : values.OrderBy(x => x);
            Assert.Equal(expected, values);
        }

        private class FixedTime : Sanakan.Services.Time.ISystemTime
        {
            private readonly DateTime _now;
            public FixedTime(DateTime now) => _now = now;
            public DateTime Now() => _now;
        }

        [Theory]
        [InlineData(OrderType.Fatigue)]
        [InlineData(OrderType.FatigueDes)]
        public void FatigueSorts_FollowTheRecoveredFatigue(OrderType type)
        {
            var now = new DateTime(2026, 11, 29, 12, 0, 0);
            var time = new FixedTime(now);
            var random = new Random(777);
            var cards = Enumerable.Range(1, 2000).Select(i => new Card
            {
                Id = (ulong)i,
                Fatigue = random.Next(0, 4) == 0 ? 0 : random.NextDouble() * 1600,
                ExpeditionEndDate = now.AddMinutes(-random.Next(2, 20000)),
            }).ToList();
            // a card that rested a long time shows no fatigue though its stored value is high
            cards.Add(new Card { Id = 3001, Fatigue = 1500, ExpeditionEndDate = now.AddDays(-30) });
            cards.Add(new Card { Id = 3002, Fatigue = 450, ExpeditionEndDate = now.AddMinutes(-5) });

            var values = CardsQueryFilter.Use(type, cards.AsQueryable(), now).Select(x => x.GetCurrentFatigue(time)).ToList();

            var expected = type == OrderType.FatigueDes ? values.OrderByDescending(x => x) : values.OrderBy(x => x);
            Assert.Equal(expected.Select(x => Math.Round(x, 6)), values.Select(x => Math.Round(x, 6)));
            Assert.Equal("Brak", cards.Single(x => x.Id == 3001).GetFatigueString(time));
            Assert.Equal("Lekkie", cards.Single(x => x.Id == 3002).GetFatigueString(time));
        }

        [Fact]
        public void FatigueSort_IsComputedByMySql()
        {
            using var db = new ModelIndexTests.MySqlContext();

            var sql = CardsQueryFilter.Use(OrderType.Fatigue, db.Cards.AsQueryable(), DateTime.Now).Select(x => x.Id).Skip(0).Take(30).ToQueryString();

            Assert.Contains("DATE_ADD(`c`.`ExpeditionEndDate`", sql);
        }

        [Fact]
        public void CritChanceSort_IsComputedByMySql()
        {
            using var db = new ModelIndexTests.MySqlContext();

            var sql = CardsQueryFilter.Use(OrderType.CritChanceDes, db.Cards.AsQueryable(), DateTime.Now).Select(x => x.Id).Skip(0).Take(30).ToQueryString();

            Assert.Contains("ORDER BY `c`.`CritChance` + CASE", sql);
        }
    }
}
