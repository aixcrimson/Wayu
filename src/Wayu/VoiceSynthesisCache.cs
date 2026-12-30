namespace Wayu;

internal sealed record VoicePlaybackParams(int SpeedPercent, int GameVolume, int LocalVolume);

internal sealed class VoiceSynthesisCache
{
    internal readonly record struct CacheKey(string Backend, string ModelId, string NormalizedText, string VoiceId, int SpeedPercent, bool Japan = false);
    internal static CacheKey KeyFor(Options o, string text, VoicePlaybackParams? playback = null) => new(o.VoiceOutputBackend, o.ActiveVoiceOutputModel,
        text, o.ActiveVoiceOutputVoice, o.UsesCloudVoiceOutput && !VoiceTtsCatalog.SupportsCloudSpeed(o.ActiveVoiceOutputModel)
            ? 100 : playback?.SpeedPercent ?? o.EffectiveVoiceOutputSpeed, o.OutgoingJapanese);

    readonly object sync = new();
    readonly LinkedList<CacheKey> order = new();
    readonly Dictionary<CacheKey, (LinkedListNode<CacheKey> Node, SynthesizedAudio Audio)> entries = [];
    int bytes;

    internal bool TryGet(CacheKey key, out SynthesizedAudio audio)
    {
        lock (sync)
        {
            if (!entries.TryGetValue(key, out var value)) { audio = default; return false; }
            order.Remove(value.Node);
            order.AddFirst(value.Node);
            audio = value.Audio;
            return true;
        }
    }

    internal void Put(CacheKey key, SynthesizedAudio audio)
    {
        if (audio.IsEmpty || audio.Samples.Length > 1024 * 1024) return;
        lock (sync)
        {
            Remove(key);
            entries.Add(key, (order.AddFirst(key), audio));
            bytes += audio.Samples.Length * sizeof(float);
            while (entries.Count > 128 || bytes > 32 * 1024 * 1024) Remove(order.Last!.Value);
        }
    }

    void Remove(CacheKey key)
    {
        if (!entries.Remove(key, out var value)) return;
        order.Remove(value.Node);
        bytes -= value.Audio.Samples.Length * sizeof(float);
    }
}
