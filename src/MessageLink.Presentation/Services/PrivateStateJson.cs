using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

/// <summary>
/// The JSON options every protected row is read and written with (PrivateState): the serializer's defaults, with generated shapes for the large rows
/// written most often, the saved list's conversations and a conversation's saved copy, and reflection for every other type. The bytes are the same either
/// way, which PrivateStateFileChecks holds, so a row reads the same whichever path wrote it.
/// </summary>
public static class PrivateStateJson
{
    public static JsonSerializerOptions Options { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions { TypeInfoResolver = JsonTypeInfoResolver.Combine(PrivateStateJsonContext.Default, new DefaultJsonTypeInfoResolver()) };
        options.MakeReadOnly();
        return options;
    }
}

[JsonSerializable(typeof(ChatSummary))]
[JsonSerializable(typeof(ChatSummary[]))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(ConversationCache.Saved))]
internal sealed partial class PrivateStateJsonContext : JsonSerializerContext;
