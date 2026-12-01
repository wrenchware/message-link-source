using System.Security.Cryptography;
using System.Text.Json;
using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

/// <summary>
/// The conversation list as last seen, kept for the next launch to draw before any provider connects: one protected row per conversation and an index
/// row naming them in list order, under <see cref="Category"/>. It is a cache of what was shown, the source of nothing.
/// </summary>
/// <remarks>
/// <para>A save writes only the rows that changed since the last one, with the index when the order or the set moved, all in one batch
/// (<see cref="PrivateState.WriteBatchAsync"/>), so a crash leaves the rows and the index that names them agreeing. It serializes and compares off the
/// caller's thread: the list used to be one blob of every conversation, a measured megabyte serialized on the interface thread after every change
/// (the owner's log, 2026-12-01: <c>save_kb=975</c> per change).</para>
/// <para>The blob (<c>cache</c>, <c>chats</c>) is read once when no index is there yet, and replaced by the rows in the same batch.</para>
/// <para>Saves take turns, and the newest list a caller hands over is the one that lands; the list the rows were last saved from is held, by reference
/// and by digest, to know what changed.</para>
/// </remarks>
public sealed class SavedChatList(PrivateState state)
{
    /// <summary>The rows' category. Not under <c>cache</c>, whose rows the store trims to the newest 64 conversation copies; left out of backups.</summary>
    public const string Category = "chat-list";
    internal const string IndexId = "index";
    internal static string RowId(string chatId) => "row:" + chatId;
    private const string BlobCategory = "cache", BlobId = "chats";

    private readonly SemaphoreSlim turn = new(1, 1);
    // What the rows on disk hold for `profile`: each conversation's summary as last saved and the digest of its JSON, and the index's order.
    // A profile not read or saved yet this run has none, so its first save writes every row and removes what the index named beside them.
    private string? profile;
    private Dictionary<string, (ChatSummary Chat, UInt128 Digest)> saved = new(StringComparer.Ordinal);
    private string[] order = [];

    /// <summary>The list as last saved for <paramref name="profile"/>, in list order; null when nothing was. Moves an older build's blob into rows once.</summary>
    public async Task<ChatSummary[]?> ReadAsync(string profile)
    {
        await turn.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(async () =>
            {
                var index = await state.ReadAsync<string[]>(profile, Category, IndexId).ConfigureAwait(false);
                if (index is null)
                {
                    var blob = await state.ReadAsync<ChatSummary[]>(profile, BlobCategory, BlobId).ConfigureAwait(false);
                    if (blob is null) return null;
                    // Drawn whether or not it could be moved (the disk full, a row that would not seal): the move is tried again at the next save.
                    try { await SaveRowsAsync(profile, blob, migrating: true).ConfigureAwait(false); }
                    catch (Exception) { Forget(); }
                    return blob;
                }
                var values = await state.ReadManyAsync(profile, Category, index.Select(RowId).ToArray()).ConfigureAwait(false);
                var chats = new List<ChatSummary>(index.Length);
                var known = new Dictionary<string, (ChatSummary, UInt128)>(StringComparer.Ordinal);
                for (var i = 0; i < index.Length; i++)
                {
                    if (values[i] is not { } json) continue;
                    ChatSummary? chat;
                    try { chat = JsonSerializer.Deserialize<ChatSummary>(json, PrivateStateJson.Options); }
                    catch (JsonException) { continue; }
                    if (chat is null || chat.Id != index[i] || !known.TryAdd(chat.Id, (chat, Digest(json)))) continue;
                    chats.Add(chat);
                }
                Know(profile, known, index);
                return chats.ToArray();
            }).ConfigureAwait(false);
        }
        catch (Exception) { Forget(); throw; }
        finally { turn.Release(); }
    }

    /// <summary>Saves <paramref name="chats"/> (the caller's own copy, not changed after) as the list for <paramref name="profile"/>.</summary>
    public async Task SaveAsync(string profile, IReadOnlyList<ChatSummary> chats)
    {
        await turn.WaitAsync().ConfigureAwait(false);
        try { await Task.Run(() => SaveRowsAsync(profile, chats, migrating: false)).ConfigureAwait(false); }
        catch (Exception) { Forget(); throw; }
        finally { turn.Release(); }
    }

    private async Task SaveRowsAsync(string profile, IReadOnlyList<ChatSummary> chats, bool migrating)
    {
        var dropBlob = false;
        if (this.profile != profile)
        {
            // What this profile's index names, so the rows of conversations gone since are removed; their contents are not read. With no index
            // (or none readable) the older build's blob goes in the same batch, whether or not it was read.
            string[]? named = null;
            if (!migrating)
            {
                try { named = await state.ReadAsync<string[]>(profile, Category, IndexId).ConfigureAwait(false); }
                catch (Exception) { named = null; }
            }
            dropBlob = named is null;
            Know(profile, new(StringComparer.Ordinal), named ?? []);
            foreach (var id in named ?? []) saved.TryAdd(id, (null!, default));
        }
        var changes = new List<(string Category, string Id, byte[]? Json)>();
        var next = new Dictionary<string, (ChatSummary Chat, UInt128 Digest)>(chats.Count, StringComparer.Ordinal);
        var ids = new List<string>(chats.Count);
        foreach (var chat in chats)
        {
            if (next.ContainsKey(chat.Id)) continue;
            ids.Add(chat.Id);
            if (saved.TryGetValue(chat.Id, out var before) && ReferenceEquals(before.Chat, chat)) { next[chat.Id] = before; continue; }
            var json = JsonSerializer.SerializeToUtf8Bytes(chat, PrivateStateJson.Options);
            var digest = Digest(json);
            next[chat.Id] = (chat, digest);
            if (before.Chat is not null && before.Digest == digest) continue;
            changes.Add((Category, RowId(chat.Id), json));
        }
        foreach (var id in saved.Keys) if (!next.ContainsKey(id)) changes.Add((Category, RowId(id), null));
        if (!ids.SequenceEqual(order, StringComparer.Ordinal)) changes.Add((Category, IndexId, JsonSerializer.SerializeToUtf8Bytes(ids, PrivateStateJson.Options)));
        if (dropBlob) changes.Add((BlobCategory, BlobId, null));
        if (changes.Count > 0) await state.WriteBatchAsync(profile, changes).ConfigureAwait(false);
        Know(profile, next, ids);
    }

    private void Know(string profile, Dictionary<string, (ChatSummary, UInt128)> rows, IReadOnlyList<string> index)
    {
        this.profile = profile;
        saved = rows;
        order = [.. index];
    }

    // A save or read that failed may have left the rows anywhere: the next save starts over from the index.
    private void Forget() => profile = null;

    private static UInt128 Digest(ReadOnlySpan<byte> json)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(json, hash);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(hash);
    }
}
