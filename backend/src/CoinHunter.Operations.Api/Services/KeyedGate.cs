namespace CoinHunter.Operations.Api.Services;

internal sealed class KeyedGate
{
    private sealed class Entry
    {
        public readonly SemaphoreSlim Semaphore = new(1);
        public int Users;
    }

    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    public async Task<IDisposable?> Enter(string key, CancellationToken token = default, bool skipBusy = false)
    {
        Entry entry;
        lock (entries)
        {
            if (!entries.TryGetValue(key, out entry!)) entries.Add(key, entry = new Entry());
            entry.Users++;
        }

        try
        {
            if (await entry.Semaphore.WaitAsync(skipBusy ? 0 : Timeout.Infinite, token))
                return new Lease(this, key, entry);
        }
        catch
        {
            ReleaseReference(key, entry);
            throw;
        }
        ReleaseReference(key, entry);
        return null;
    }

    private void ReleaseReference(string key, Entry entry)
    {
        lock (entries)
        {
            if (--entry.Users != 0) return;
            entries.Remove(key);
            entry.Semaphore.Dispose();
        }
    }

    private sealed class Lease(KeyedGate owner, string key, Entry entry) : IDisposable
    {
        public void Dispose()
        {
            entry.Semaphore.Release();
            owner.ReleaseReference(key, entry);
        }
    }
}
