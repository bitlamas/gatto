using Gatto.Core.Client;
using Gatto.Core.Session;

namespace Gatto.Core.Loop;

//what gatto sends after a reply the server cut part way, a user-role record that is never the user's words
internal static class ContinueRecord
{
    public const string By = "gatto";

    public const string Text = "Your reply was cut off by the server. Continue from where it stopped.";

    public const string Notice = "reply cut off by the server, asked to continue";

    public static ChatMessage Build(Conversation convo) => convo.ImageRecord(Text, null, By);
}
