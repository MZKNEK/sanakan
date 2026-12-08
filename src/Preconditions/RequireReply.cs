#pragma warning disable 1591

using Discord.Commands;
using System;
using System.Threading.Tasks;

namespace Sanakan.Preconditions
{
    // separates overloads that take the message id from the ones that read it from a reply
    public class RequireReply : PreconditionAttribute
    {
        private readonly bool _reply;

        public RequireReply(bool reply = true) => _reply = reply;

        public static bool IsReply(ICommandContext context)
            => context.Message?.Reference?.MessageId.IsSpecified ?? false;

        public override Task<PreconditionResult> CheckPermissionsAsync(ICommandContext context, CommandInfo command, IServiceProvider services)
        {
            if (IsReply(context) == _reply)
                return Task.FromResult(PreconditionResult.FromSuccess());

            return Task.FromResult(PreconditionResult.FromError(_reply
                ? "To polecenie trzeba wysłać jako odpowiedź na wiadomość."
                : "To polecenie nie może być odpowiedzią na wiadomość."));
        }
    }
}
