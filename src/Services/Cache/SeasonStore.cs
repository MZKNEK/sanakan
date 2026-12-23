#pragma warning disable 1591

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sanakan.Extensions;
using Sanakan.ShindenCompat.Models;
using Sanakan.ShindenCompat.Models.Entities;

namespace Sanakan.Services.Cache
{
    public class SeasonSnapshot
    {
        public int Year { get; set; }
        public AnimeSeason Season { get; set; }
        public DateTime UpdatedAt { get; set; }
        public List<ulong> Titles { get; set; } = new List<ulong>();
        public List<ulong> Characters { get; set; } = new List<ulong>();

        public string Key => KeyOf(Year, Season);

        public int Index => IndexOf(Year, Season);

        public string Name()
        {
            var name = Season switch
            {
                AnimeSeason.Winter => "zima",
                AnimeSeason.Spring => "wiosna",
                AnimeSeason.Summer => "lato",
                _ => "jesień",
            };
            return $"{name} {Year}";
        }

        public static string KeyOf(int year, AnimeSeason season) => $"{year}-{season.ToString().ToLower()}";

        public static int IndexOf(int year, AnimeSeason season) => year * 4 + (int)season;

        public static (int Year, AnimeSeason Season) Of(DateTime date) => (date.Year, (AnimeSeason)((date.Month - 1) / 3));

        public static SeasonSnapshot From(int year, AnimeSeason season, CurrentSeason value, DateTime now) => new SeasonSnapshot
        {
            Year = year,
            Season = season,
            UpdatedAt = now,
            Titles = (value.Titles ?? new List<ulong>()).Distinct().ToList(),
            Characters = (value.Characters ?? new List<ulong>()).Distinct().ToList(),
        };

        public static bool TryParseKey(string key, out int year, out AnimeSeason season)
        {
            year = 0;
            season = AnimeSeason.Winter;

            var parts = key?.Trim().Split('-');
            if (parts == null || parts.Length != 2 || !int.TryParse(parts[0], out year) || year < 1900 || year > 3000)
                return false;

            AnimeSeason? parsed = parts[1].ToLowerInvariant() switch
            {
                "winter" => AnimeSeason.Winter,
                "spring" => AnimeSeason.Spring,
                "summer" => AnimeSeason.Summer,
                "autumn" or "fall" => AnimeSeason.Autumn,
                _ => null,
            };

            season = parsed ?? AnimeSeason.Winter;
            return parsed.HasValue;
        }
    }

    // Error tells why the last fetch failed, Season may then still hold an older copy;
    // Empty means Shinden has no such season, anything else that it did not answer.
    public record SeasonResult(SeasonSnapshot Season, string Error)
    {
        public bool NotFound => Season == null && Error == SeasonStore.Empty;
    }

    // Seasons are fetched from Shinden when needed and kept in memory only, any season can be fetched again.
    public class SeasonStore
    {
        public const string Empty = "Empty response";

        private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);
        private readonly Dictionary<string, SeasonSnapshot> _seasons = new Dictionary<string, SeasonSnapshot>();
        private readonly Dictionary<string, (DateTime At, string Error)> _failed = new Dictionary<string, (DateTime At, string Error)>();
        private readonly TimeSpan _maxAge;
        private readonly TimeSpan _retryAfter;
        private string _currentKey;
        private DateTime _currentAt = DateTime.MinValue;
        private DateTime _currentFailedAt = DateTime.MinValue;

        public SeasonStore(TimeSpan maxAge, TimeSpan retryAfter)
        {
            _maxAge = maxAge;
            _retryAfter = retryAfter;
        }

        public string LastError { get; private set; }

        public DateTime? FailedAt => _currentFailedAt == DateTime.MinValue ? null : _currentFailedAt;

        public SeasonSnapshot Current => Peek(_currentKey);

        public SeasonSnapshot Peek(string key)
        {
            lock (_seasons)
                return key != null && _seasons.TryGetValue(key, out var season) ? season : null;
        }

        public List<SeasonSnapshot> All()
        {
            lock (_seasons)
                return _seasons.Values.OrderByDescending(x => x.Index).ToList();
        }

        // the season Shinden calls current, kept until it is older than maxAge; fetch returns null or throws when there is nothing usable
        public async Task<SeasonSnapshot> GetCurrentAsync(Func<Task<CurrentSeason>> fetch, DateTime now, bool force = false)
        {
            if (!force && !CurrentNeedsRefresh(now)) return Current;

            await _lock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!force && !CurrentNeedsRefresh(now)) return Current;

                try
                {
                    var value = await fetch().ConfigureAwait(false);
                    if (HasData(value))
                    {
                        var (year, season) = value.Year.HasValue && value.Season.HasValue
                            ? (value.Year.Value, value.Season.Value) : SeasonSnapshot.Of(now);

                        var snapshot = SeasonSnapshot.From(year, season, value, now);
                        lock (_seasons)
                        {
                            _seasons[snapshot.Key] = snapshot;
                            _failed.Remove(snapshot.Key);
                            _currentKey = snapshot.Key;
                        }
                        _currentAt = now;
                        LastError = null;
                        return snapshot;
                    }
                    LastError = Empty;
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                }

                _currentFailedAt = now;
                return Current;
            }
            finally
            {
                _lock.Release();
            }
        }

        // a season kept in memory is returned until it is older than maxAge, a failed fetch is retried after retryAfter;
        // when Shinden does not answer an older copy is returned
        public async Task<SeasonResult> GetAsync(int year, AnimeSeason season, Func<Task<CurrentSeason>> fetch, DateTime now, bool force = false)
        {
            var key = SeasonSnapshot.KeyOf(year, season);
            if (!force && TryCached(key, now, out var cached)) return cached;

            await _lock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!force && TryCached(key, now, out cached)) return cached;

                string error;
                try
                {
                    var value = await fetch().ConfigureAwait(false);
                    if (HasData(value))
                    {
                        var snapshot = SeasonSnapshot.From(year, season, value, now);
                        lock (_seasons)
                        {
                            _seasons[key] = snapshot;
                            _failed.Remove(key);
                        }
                        return new SeasonResult(snapshot, null);
                    }
                    error = Empty;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }

                lock (_seasons)
                    _failed[key] = (now, error);

                return new SeasonResult(Peek(key), error);
            }
            finally
            {
                _lock.Release();
            }
        }

        private bool TryCached(string key, DateTime now, out SeasonResult result)
        {
            lock (_seasons)
            {
                _seasons.TryGetValue(key, out var season);
                var failed = _failed.TryGetValue(key, out var f) ? f : (At: DateTime.MinValue, Error: null);

                if (season != null && now - season.UpdatedAt < _maxAge)
                {
                    result = new SeasonResult(season, null);
                    return true;
                }

                result = new SeasonResult(season, failed.Error);
                // a season Shinden does not have is not asked for again on every pack opened
                return now - failed.At < _retryAfter;
            }
        }

        private static bool HasData(CurrentSeason value)
            => value != null && (!value.Titles.IsNullOrEmpty() || !value.Characters.IsNullOrEmpty());

        private bool CurrentNeedsRefresh(DateTime now)
            => now - _currentAt >= _maxAge && now - _currentFailedAt >= _retryAfter;
    }
}
