using Microsoft.AspNetCore.Components.Authorization;
using System.Collections.Concurrent;

namespace DBADashWeb.Data;

/// <summary>
/// How much is done at once for one person, whatever they have open, so that they can't slow it down for everyone else.  The rest of theirs
/// waits its turn.
/// </summary>
public sealed class WorkLimits
{
    /// <summary>Enough for a few tabs that each load several things</summary>
    public const int QueriesPerPerson = 6;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> queries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> drawings = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Drawing uses all of a processor, so only some of them are given to it</summary>
    private readonly SemaphoreSlim processors;

    public WorkLimits() : this(Math.Max(1, Environment.ProcessorCount / 4)) { }

    internal WorkLimits(int drawingPlaces) => processors = new SemaphoreSlim(drawingPlaces);

    /// <summary>Waits until the person can run another query.  Dispose what it returns when the query is done.</summary>
    public async Task<IDisposable> StartQueryAsync(string person, CancellationToken token) => await EnterAsync(queries.GetOrAdd(person, _ => new SemaphoreSlim(QueriesPerPerson)), token);

    /// <summary>Does work that uses a processor, away from the page's thread.  One thing at a time for each person</summary>
    public async Task<T> DrawAsync<T>(string person, Func<T> draw, CancellationToken token)
    {
        // Their own turn first, so that only one of theirs is ever waiting with everyone else's
        using var own = await EnterAsync(drawings.GetOrAdd(person, _ => new SemaphoreSlim(1)), token);
        using var place = await EnterAsync(processors, token);
        return await Task.Run(draw, token);
    }

    private static async Task<IDisposable> EnterAsync(SemaphoreSlim places, CancellationToken token)
    {
        await places.WaitAsync(token);
        return new Place(places);
    }

    private sealed class Place(SemaphoreSlim places) : IDisposable
    {
        private int isDone;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref isDone, 1) == 0) places.Release();
        }
    }
}

/// <summary>Draws for the person whose page it is</summary>
public sealed class DrawingQueue(WorkLimits limits, AuthenticationStateProvider authentication)
{
    public async Task<T> RunAsync<T>(Func<T> draw, CancellationToken token) =>
        await limits.DrawAsync((await authentication.GetAuthenticationStateAsync()).User.Identity?.Name ?? string.Empty, draw, token);
}
