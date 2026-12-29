using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.Network.Structures;

namespace RetainerPriceAdjuster.Engine;

public enum ListingCollectState
{
    Idle,
    Waiting,
    Done,
    TimedOut,
}

/// <summary>
/// Collects current market listings for one item.
///
/// When the game's "Compare prices" window is opened for an item, the server sends the
/// current listings in batches (10 per packet). We hook IMarketBoard.OfferingsReceived,
/// correlate by RequestId, and treat a batch smaller than 10 as the final batch.
/// </summary>
public sealed class ListingCollector : IDisposable
{
    private const int ListingsPerBatch = 10;

    private readonly object _lock = new();
    private readonly List<IMarketBoardItemListing> _listings = new();

    public ListingCollectState State { get; private set; } = ListingCollectState.Idle;
    public IReadOnlyList<IMarketBoardItemListing> Results { get; private set; } = Array.Empty<IMarketBoardItemListing>();

    /// <summary>
    /// True as soon as the first batch is sorted by price ascending and contains at
    /// least one listing of the wanted HQ/NQ kind. The market board sends listings in
    /// price order, so the lowest matching price is then already in hand and the
    /// caller may decide without waiting for the remaining batches.
    /// </summary>
    public bool EarlyReady { get; private set; }

    private int _requestId = -1;
    private long _deadline;
    private bool _wantHq;

    // Request id of the query we just finished. Survives Begin() so batches still
    // in flight from it are not mistaken for the next query's data.
    private int _ignoreRequestId = -1;

    public ListingCollector()
    {
        Plugin.MarketBoard.OfferingsReceived += OnOfferingsReceived;
    }

    /// <summary>Start collecting for a new item. Call right after firing the "Compare prices" callback.</summary>
    public void Begin(int timeoutMs, bool wantHq)
    {
        lock (_lock)
        {
            State = ListingCollectState.Waiting;
            _requestId = -1;
            _listings.Clear();
            _wantHq = wantHq;
            EarlyReady = false;
            Results = Array.Empty<IMarketBoardItemListing>();
            _deadline = Environment.TickCount64 + timeoutMs;
        }
    }

    public void Cancel()
    {
        lock (_lock)
        {
            State = ListingCollectState.Idle;
            _requestId = -1;
            _listings.Clear();
            EarlyReady = false;
        }
    }

    /// <summary>
    /// Marks the current query as finished so any of its batches still in flight are
    /// ignored. Call right after Cancel() or before restarting a collection; otherwise
    /// trailing packets of the finished query can be latched as the next query's data
    /// (we decide on the first batch, but the game keeps streaming the rest).
    /// </summary>
    public void Retire()
    {
        lock (_lock)
        {
            if (_requestId != -1)
                _ignoreRequestId = _requestId;
            _requestId = -1;
        }
    }

    /// <summary>
    /// Call once per frame while Waiting. Returns true when collection finished
    /// (all batches received, or the deadline passed). Check State afterwards.
    /// </summary>
    public bool Poll()
    {
        lock (_lock)
        {
            if (State != ListingCollectState.Waiting)
            {
                // Done or TimedOut: collection finished, caller should consume Results.
                // Idle means nothing was requested, so there is nothing to consume.
                return State != ListingCollectState.Idle;
            }

            if (Environment.TickCount64 >= _deadline)
            {
                State = ListingCollectState.TimedOut;
                Results = _listings.ToArray();
                return true;
            }

            return false;
        }
    }

    private void OnOfferingsReceived(IMarketBoardCurrentOfferings offerings)
    {
        lock (_lock)
        {
            if (State != ListingCollectState.Waiting)
                return;

            if (offerings.RequestId == _ignoreRequestId)
                return; // trailing batch of the query we just finished; not our data

            if (_requestId == -1)
                _requestId = offerings.RequestId;
            else if (offerings.RequestId != _requestId)
                return; // data for some other market board query; ignore

            _listings.AddRange(offerings.ItemListings);
            Results = _listings.ToArray();

            if (offerings.ItemListings.Count < ListingsPerBatch)
            {
                State = ListingCollectState.Done;
            }
            else
            {
                // Keep a usable snapshot as soon as the batches are sorted and contain
                // something of the kind we care about (see EarlyReady).
                var sorted = true;
                for (var i = 1; i < _listings.Count; i++)
                {
                    if (_listings[i].PricePerUnit < _listings[i - 1].PricePerUnit)
                    {
                        sorted = false;
                        break;
                    }
                }

                EarlyReady = sorted && _listings.Any(l => l.IsHq == _wantHq);
            }
        }
    }

    public void Dispose()
    {
        Plugin.MarketBoard.OfferingsReceived -= OnOfferingsReceived;
    }
}