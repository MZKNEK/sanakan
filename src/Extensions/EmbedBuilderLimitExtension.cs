#pragma warning disable 1591

using System;
using System.Linq;
using Discord;

namespace Sanakan.Extensions
{
    public static class EmbedBuilderLimitExtension
    {
        // Discord rejects an embed over the total limit: the description and field values longer than a common cap
        // are cut to it, so the longest texts give way first and none of them disappears
        public static EmbedBuilder FitToEmbedLimit(this EmbedBuilder builder, int limit = EmbedBuilder.MaxEmbedLength)
        {
            var over = builder.Length - limit;
            if (over <= 0) return builder;

            var lengths = builder.Fields.Select(x => x.Value?.ToString()?.Length ?? 0).Append(builder.Description?.Length ?? 0).ToList();
            int cap = 3, high = Math.Max(3, lengths.Max());
            while (cap < high)
            {
                var mid = (cap + high + 1) / 2;
                if (lengths.Sum(x => Math.Max(0, x - mid)) >= over) cap = mid;
                else high = mid - 1;
            }

            if (builder.Description?.Length > cap)
                builder.Description = builder.Description.TrimToLength(cap);

            foreach (var field in builder.Fields)
            {
                var value = field.Value?.ToString() ?? "";
                if (value.Length > cap)
                    field.Value = value.TrimToLength(cap);
            }

            return builder;
        }
    }
}
