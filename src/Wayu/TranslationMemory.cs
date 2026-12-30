namespace Wayu;

internal readonly record struct TranslationKey
{
    readonly string? block;
    internal string Body { get; }
    internal string Block => block ?? "";
    internal TranslationKey(string body, string? block = null) { Body = body; this.block = string.IsNullOrEmpty(block) ? "" : block; }
}

internal sealed class TranslationKeyComparer(StringComparer bodyComparer) : IEqualityComparer<TranslationKey>
{
    public bool Equals(TranslationKey x, TranslationKey y) =>
        string.Equals(x.Block, y.Block, StringComparison.Ordinal) && bodyComparer.Equals(x.Body, y.Body);

    public int GetHashCode(TranslationKey obj) =>
        HashCode.Combine(obj.Body == null ? 0 : bodyComparer.GetHashCode(obj.Body), StringComparer.Ordinal.GetHashCode(obj.Block));
}

// Owned by one main window. Only completed results can outlive a session.
internal sealed class TranslationMemory
{
    internal sealed record Entry(string Text, long Request, int Session, Source Source);

    // The translator locks the lane around lookup, pending-request registration
    // and completion. A hit changes recency and needs the same lock as a write.
    internal sealed class Lru(StringComparer comparer)
    {
        const int Capacity = 200;
        Dictionary<TranslationKey, LinkedListNode<(TranslationKey Key, Entry Result)>> index = new(new TranslationKeyComparer(comparer));
        LinkedList<(TranslationKey Key, Entry Result)> order = new();
        internal int Count => index.Count;

        void Touch(LinkedListNode<(TranslationKey Key, Entry Result)> node)
        {
            if (node == order.Last) return;
            order.Remove(node);
            order.AddLast(node);
        }

        internal Entry? Get(string body) => Get(new TranslationKey(body));
        internal bool Put(string body, Entry entry) => Put(new TranslationKey(body), entry);

        internal Entry? Get(TranslationKey key)
        {
            if (!index.TryGetValue(key, out var node)) return null;
            Touch(node);
            return node.Value.Result;
        }

        internal bool Put(TranslationKey key, Entry entry)
        {
            if (index.TryGetValue(key, out var node))
            {
                node.Value = (node.Value.Key, entry);
                Touch(node);
                return false;
            }
            if (Count == Capacity)
            {
                // Recycle the oldest node instead of allocating one per miss.
                node = order.First!;
                index.Remove(node.Value.Key);
                node.Value = (key, entry);
                Touch(node);
                index.Add(key, node);
                return true;
            }
            index.Add(key, order.AddLast((key, entry)));
            return false;
        }

        // The new lane is still private. Move both collections together, leaving
        // any late callback from the previous session its own empty collections.
        internal void TakeFrom(Lru previous)
        {
            lock (previous)
            {
                (index, previous.index) = (previous.index, index);
                (order, previous.order) = (previous.order, order);
            }
        }
    }

    internal sealed class Store
    {
        internal Lru Incoming { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal Lru Outgoing { get; } = new(StringComparer.Ordinal);
    }

    // Profile includes the model and the credential slot ID. Never retain the
    // client, the credential value, or any session callbacks in this object.
    readonly record struct Scope(ModelProfile Profile, string Endpoint, bool IncomingJapanese, bool OutgoingJapanese, string Language);
    (Scope Scope, Store Store)? active;

    internal void Clear() => active = null;

    internal void CheckModel(ModelProfile profile)
    {
        if (active is { } last && last.Scope.Profile != profile) Clear();
    }

    // Called on the UI thread before the new session starts its workers.
    internal void Attach(Store store, ModelClient translation, TranslationPlan plan)
    {
        if (translation.TranslationEndpoint is not { } endpoint)
        {
            Clear();
            return;
        }
        var scope = new Scope(endpoint.Profile, endpoint.Scope, plan.IncomingJapanese, plan.OutgoingJapanese, plan.Resources.ContentId);
        if (active is { } last && last.Scope == scope)
        {
            store.Incoming.TakeFrom(last.Store.Incoming);
            store.Outgoing.TakeFrom(last.Store.Outgoing);
        }
        active = (scope, store);
    }
}

public sealed partial class Translator
{
    internal TranslationMemory.Store Memory { get; } = new();
    internal void UseMemory(TranslationMemory memory, ModelScheduler? scheduler = null)
    {
        if (scheduler != null) jobs.Attach(scheduler);
        memory.Attach(Memory, services.Translation, Plan);
        inPeak = Memory.Incoming.Count;
        outPeak = Memory.Outgoing.Count;
    }
}
