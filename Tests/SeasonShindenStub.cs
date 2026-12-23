using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sanakan.Config.Model;
using Sanakan.Services.Time;

namespace Artifacts
{
    // Shinden answering only season requests: Current for the current season, Seasons by "year-season" as sent in the query.
    internal sealed class SeasonShindenStub : HttpMessageHandler
    {
        public string Current { get; set; }
        public Dictionary<string, string> Seasons { get; } = new Dictionary<string, string>();
        public bool Down { get; set; }
        public int Requests { get; private set; }

        public Sanakan.Services.Shinden Service(ISystemTime time) => new Sanakan.Services.Shinden(
            Sanakan.ShindenCompat.ShindenClient.Create(new ConfigShinden { Token = "token", UserAgent = "tests", Marmolade = "marmolade" }, null, this, TimeSpan.FromSeconds(5)),
            null, null, new ListLogger(), time);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (Down)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));

            string json = null;
            if (request.RequestUri.AbsolutePath == "/compat/php-api/anime/current-season")
            {
                var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
                json = query["year"] == null ? Current : Seasons.GetValueOrDefault($"{query["year"]}-{query["season"]}", @"{ ""titles"": [], ""characters"": [] }");
            }

            return Task.FromResult(json == null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }

        public static string Season(int year, string season, params ulong[] characters)
            => $@"{{ ""season"": {{ ""year"": {year}, ""season"": ""{season}"" }}, ""titles"": [ 1 ], ""characters"": [ {string.Join(", ", characters)} ] }}";
    }
}
