/// #542: byte-budgeted LRU cache of int -> 'v, with a per-entry size ceiling. Overflow evicts the
/// least-recently-used entry one at a time; there is no code path that empties the cache wholesale.
/// Used by KeyedStorageFileSystemAsync as the Layer-1 in-memory entry cache.
module SutilOxide.EntryCache

open System.Collections.Generic
open SutilOxide.FileSystem

// fsimgo#1443: recency is an intrusive doubly-linked list over uids (prevOf/nextOf + head/tail,
// sentinel -1; uids are non-negative) -- touch relinks in O(1) and the eviction victim reads off
// the head in O(1). This replaces #552's access-tick scheme, whose eviction was an O(n) scan over
// resident entries: under sustained budget pressure every Put paid that scan.
type LruByteCache<'v>(sizeOf: 'v -> int, initialBudgetBytes: int, entryCeilingBytes: int) =
    let store = Dictionary<int, 'v>()
    let sizes = Dictionary<int, int>()
    let prevOf = Dictionary<int, int>()
    let nextOf = Dictionary<int, int>()
    let mutable head = -1   // least recently used
    let mutable tail = -1   // most recently used
    let mutable totalBytes = 0
    let mutable budgetBytes = initialBudgetBytes

    let mutable hits = 0
    let mutable misses = 0
    let mutable evictions = 0
    let mutable admissionRefused = 0
    let mutable highWaterEntries = 0
    let mutable highWaterBytes = 0

    let unlink (uid: int) =
        match prevOf.TryGetValue uid with
        | false, _ -> ()
        | true, p ->
            let n = nextOf.[uid]
            if p >= 0 then nextOf.[p] <- n else head <- n
            if n >= 0 then prevOf.[n] <- p else tail <- p
            prevOf.Remove uid |> ignore
            nextOf.Remove uid |> ignore

    let pushMru (uid: int) =
        prevOf.[uid] <- tail
        nextOf.[uid] <- -1
        if tail >= 0 then nextOf.[tail] <- uid else head <- uid
        tail <- uid

    let touch (uid: int) =
        // Already most-recent: the hot repeat-read path relinks nothing
        if tail <> uid then
            unlink uid
            pushMru uid

    let removeInternal (uid: int) =
        match store.TryGetValue uid with
        | true, _ ->
            totalBytes <- totalBytes - sizes.[uid]
            store.Remove uid |> ignore
            sizes.Remove uid |> ignore
            unlink uid
        | false, _ -> ()

    let evictOneLru () =
        let uid = head
        if uid >= 0 then
            removeInternal uid
            evictions <- evictions + 1

    let bumpHighWater () =
        highWaterEntries <- max highWaterEntries store.Count
        highWaterBytes <- max highWaterBytes totalBytes

    let evictWhileOverBudget () =
        // The `store.Count > 1` guard is what makes "never empties itself wholesale" structural:
        // eviction always leaves at least the most-recently-inserted/touched entry resident.
        while totalBytes > budgetBytes && store.Count > 1 do
            evictOneLru ()

    member _.Count = store.Count
    member _.Bytes = totalBytes
    member _.Budget = budgetBytes
    member _.EntryCeiling = entryCeilingBytes

    member _.ContainsKey(uid: int) : bool = store.ContainsKey uid

    member _.TryGet(uid: int) : 'v option =
        match store.TryGetValue uid with
        | true, v ->
            hits <- hits + 1
            touch uid
            Some v
        | false, _ ->
            misses <- misses + 1
            None

    /// Insert/replace. An entry above the per-entry ceiling is never admitted (refused, not
    /// evicted-immediately-after) -- this is what keeps one oversized entry (e.g. project.json)
    /// from displacing the rest of the working set.
    member this.Put(uid: int, v: 'v) =
        let size = sizeOf v
        // A negative uid would collide with the list's -1 sentinel and corrupt the chain: refuse it
        if size > entryCeilingBytes || uid < 0 then
            admissionRefused <- admissionRefused + 1
            removeInternal uid
        else
            removeInternal uid
            store.[uid] <- v
            sizes.[uid] <- size
            totalBytes <- totalBytes + size
            pushMru uid
            evictWhileOverBudget ()
        bumpHighWater ()

    /// Unconditional -- never gated by the eviction guard in Put. Remove is a caller-directed
    /// delete (the entry is actually gone from the backing store), not an eviction-under-pressure
    /// decision, so it must succeed even when this is the last cached entry (#542 red-team finding).
    member _.Remove(uid: int) = removeInternal uid

    /// Drop every cached entry -- for when the backing store has discarded writes this cache recorded. fsimgo#569
    member _.Clear() =
        store.Clear(); sizes.Clear(); prevOf.Clear(); nextOf.Clear()
        head <- -1; tail <- -1; totalBytes <- 0

    member _.SetBudget(bytes: int) =
        budgetBytes <- bytes
        evictWhileOverBudget ()

    member _.Stats() : LayerStats =
        { Hits = hits; Misses = misses; Evictions = evictions; Flushes = 0
          AdmissionRefused = admissionRefused; Entries = store.Count; Bytes = totalBytes
          HighWaterEntries = highWaterEntries; HighWaterBytes = highWaterBytes
          BudgetBytes = budgetBytes; EntryCeilingBytes = entryCeilingBytes; Enabled = true
          TransactionsOpened = 0; ReadsIssued = misses }

    /// Zero the counters. Never touches cached entries -- see `project fs-stats reset`.
    member _.ResetCounters() =
        hits <- 0; misses <- 0; evictions <- 0; admissionRefused <- 0
        highWaterEntries <- store.Count; highWaterBytes <- totalBytes
