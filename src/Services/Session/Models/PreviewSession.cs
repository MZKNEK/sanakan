#pragma warning disable 1591

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Discord;
using Discord.Commands;
using Sanakan.Services.PocketWaifu;

namespace Sanakan.Services.Session.Models
{
    // reactions under a character or title preview; each works once
    public class PreviewSession : Session
    {
        public const long PreviewTimeoutMs = 120000;

        private readonly IUserMessage _message;
        private readonly PreviewAction[] _actions;
        private readonly Func<PreviewAction, IMessageChannel, IUser, Task> _run;
        private readonly Embed _embedWithoutLegend;
        private readonly HashSet<PreviewAction> _used = new HashSet<PreviewAction>();
        private readonly Lock _lock = new();

        public PreviewSession(IUser owner, IUserMessage message, PreviewAction[] actions, Func<PreviewAction, IMessageChannel, IUser, Task> run,
            Embed embedWithoutLegend = null) : base(owner)
        {
            Event = ExecuteOn.ReactionAdded;
            RunMode = RunMode.Async;
            TimeoutMs = PreviewTimeoutMs;

            _message = message;
            _actions = actions;
            _run = run;
            _embedWithoutLegend = embedWithoutLegend;

            OnExecute = ExecuteAction;
            OnDispose = DisposeAction;
        }

        private async Task<bool> ExecuteAction(SessionContext context, Session session)
        {
            if (context.Message?.Id != _message.Id)
                return false;

            var action = SearchPreview.ActionFor(context.ReactionAdded?.Emote);
            if (action == null || !_actions.Contains(action.Value))
                return false;

            bool allUsed;
            lock (_lock)
            {
                if (!_used.Add(action.Value))
                    return false;

                allUsed = _used.Count == _actions.Length;
            }

            await _run(action.Value, context.Channel, context.User);
            return allUsed;
        }

        private async Task DisposeAction()
        {
            if (_embedWithoutLegend != null)
            {
                try
                {
                    await _message.ModifyAsync(x => x.Embed = _embedWithoutLegend);
                }
                catch (Exception) { }
            }

            foreach (var emote in _actions.Select(SearchPreview.EmoteFor))
            {
                try
                {
                    await _message.RemoveAllReactionsForEmoteAsync(emote);
                }
                catch (Exception)
                {
                    // without the manage messages permission (or in DM) only the bot's own reactions can go
                    try
                    {
                        await _message.RemoveReactionAsync(emote, _message.Author);
                    }
                    catch (Exception) { }
                }
            }
        }
    }
}
