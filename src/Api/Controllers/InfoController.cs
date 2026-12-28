#pragma warning disable 1591

using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Discord.Commands;
using System.Linq;
using System;
using Sanakan.Services;
using Sanakan.Config;
using Sanakan.Extensions;
using Sanakan.Api.Models;
using Sanakan.Services.PocketWaifu;

namespace Sanakan.Api.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class InfoController : ControllerBase
    {
        private readonly Helper _helper;
        private readonly IConfig _config;
        private readonly ILogger _logger;

        public InfoController(Helper helper, IConfig config, ILogger logger)
        {
            _helper = helper;
            _config = config;
            _logger = logger;
        }

        /// <summary>
        /// Pobiera wszystkie sklepiki z ofertami, opisami, cenami i walutami zgodnymi z komendami bota (bez logowania).
        /// </summary>
        [HttpGet("shops"), AllowAnonymous, ProducesResponseType(typeof(List<Shop>), 200)]
        public IActionResult GetShopList([FromServices] Waifu waifu)
            => Ok(Enum.GetValues<ShopType>().Select(type => Shop.From(waifu, type)).ToList());

        /// <summary>
        /// Pobiera ofertę wybranego sklepiku z opisami przedmiotów, cenami i walutą (bez logowania).
        /// </summary>
        /// <param name="type">normal (0) — Sklepik za TC; pvp (1) — Koszary za PC; activity (2) — Kiosk za AC.</param>
        /// <response code="400">Nieznany typ sklepiku.</response>
        [HttpGet("shops/{type}"), AllowAnonymous, ProducesResponseType(typeof(Shop), 200)]
        public IActionResult GetShop(ShopType type, [FromServices] Waifu waifu)
        {
            if (!Enum.IsDefined(typeof(ShopType), type))
                return "Unknown shop type!".ToResponse(400);

            return Ok(Shop.From(waifu, type));
        }

        /// <summary>
        /// Pobiera publiczną listę poleceń bota
        /// </summary>
        /// <response code="500">Internal Server Error</response>
        [HttpGet("commands"), AllowAnonymous]
        public ActionResult<Commands> GetCommansInfoAsync()
        {
            try
            {
                return new Commands
                {
                    Prefix = _config.Get().Prefix,
                    Modules = GetInfoAboutModules(_helper.PublicModulesInfo)
                };
            }
            catch(Exception ex)
            {
                _logger?.LogError($"API: info commands: {ex}");
                return "Internal Server Error".ToResponse(500);
            }
        }

        /// <summary>
        /// Pobiera listę poleceń moderatorskich i debug bota (token strony lub nagłówek x-app-key z uprawnieniem Sansite)
        /// </summary>
        /// <response code="500">Internal Server Error</response>
        [HttpGet("commands/private"), Authorize(Policy = "Sansite")]
        public ActionResult<Commands> GetPrivateCommandsInfoAsync()
        {
            try
            {
                return new Commands
                {
                    Prefix = _config.Get().Prefix,
                    Modules = GetInfoAboutModules(_helper.PrivateModulesInfo.Values)
                };
            }
            catch(Exception ex)
            {
                _logger?.LogError($"API: info commands: {ex}");
                return "Internal Server Error".ToResponse(500);
            }
        }

        private List<Models.Module> GetInfoAboutModules(IEnumerable<ModuleInfo> modules)
        {
            var mod = new List<Models.Module>();
            foreach (var item in modules)
            {
                var mInfo = new Models.Module
                {
                    Name = item.Name,
                    SubModules = new List<SubModule>()
                };

                if (mod.Any(x => x.Name.Equals(item.Name)))
                    mInfo = mod.First(x => x.Name.Equals(item.Name));
                else mod.Add(mInfo);

                var subMInfo = new SubModule()
                {
                    Prefix = item.Aliases.FirstOrDefault(),
                    Commands = new List<Command>(),
                    PrefixAliases = new List<string>()
                };

                foreach(var ali in item.Aliases)
                {
                    if (!ali.Equals(subMInfo.Prefix))
                        subMInfo.PrefixAliases.Add(ali);
                }

                foreach (var cmd in item.Commands)
                {
                    if (!string.IsNullOrEmpty(cmd.Name) && !cmd.IsHidden())
                    {
                        var cc = new Command()
                        {
                            Name = cmd.Name,
                            Example = cmd.Remarks,
                            Description = cmd.Summary,
                            Aliases = new List<string>(),
                            Attributes = new List<Models.CommandAttribute>()
                        };

                        foreach(var atr in cmd.Parameters)
                        {
                            cc.Attributes.Add(new Models.CommandAttribute
                            {
                                Name = atr.Name,
                                Description = atr.Summary
                            });
                        }

                        foreach(var al in cmd.Aliases)
                        {
                            var alss = GetBoreboneCmdAlias(subMInfo.PrefixAliases, subMInfo.Prefix, al);
                            if (!cc.Aliases.Any(x => x.Equals(alss)))
                                cc.Aliases.Add(alss);
                        }
                        subMInfo.Commands.Add(cc);
                    }
                }
                mInfo.SubModules.Add(subMInfo);
            }
            return mod;
        }

        private string GetBoreboneCmdAlias(List<string> moduleAli, string modulePrex, string cmdAlias)
        {
            if (!string.IsNullOrEmpty(modulePrex))
                cmdAlias = cmdAlias.Replace(modulePrex + " ", "");

            foreach(var ali in moduleAli)
                cmdAlias  = cmdAlias.Replace(ali + " ", "");

            return cmdAlias;
        }
    }
}