// From https://github.com/janestreet/core_kernel/tree/774a6821b14cbcdcde02cbbca1984ea32bf06184
namespace WoofWare.WeakHashTable

open System
open System.Collections.Generic
open System.Collections.Concurrent
open System.Runtime.CompilerServices
open System.Threading

/// Indicates that you tried to add a value to a WeakHashTable under a key that already had a value.
///
/// Contains the key that already had a value.
exception KeyAlreadyInUseException of obj

type private Notifications<'Key> =
    {
        Pending : ConcurrentQueue<LinkedList<'Key>>
        mutable Callback : unit -> unit
    }

// A tracker lives as long as its value. Neither the callback nor a key (which could
// itself refer to the table) may provide a strong path from the tracker to the owner.
type private CleanupTracker<'Key, 'Value when 'Value : not struct>
    (owner : WeakReference<Notifications<'Key>>, value : 'Value)
    =
    let target = WeakReference<'Value> value
    let keys = WeakReference<LinkedList<'Key>> null

    // All bindings for this lifetime share one short weak reference. Resurrection
    // can restore a ConditionalWeakTable association, but cannot restore this target.
    member _.Target = target

    member _.IsLive =
        let mutable current = Unchecked.defaultof<'Value>
        target.TryGetTarget &current

    member _.Register (key : 'Key) =
        let group =
            match keys.TryGetTarget () with
            | true, group -> group
            | false, _ ->
                let group = LinkedList<'Key> ()
                keys.SetTarget group
                group

        struct (group.AddLast key, keys)

    override _.Finalize () =
        match owner.TryGetTarget () with
        | false, _ -> ()
        | true, notifications ->
            // Only the table's thread reads or mutates the list. The finalizer just
            // hands it over, even if the owner is currently removing a registration.
            match keys.TryGetTarget () with
            | true, group -> notifications.Pending.Enqueue group
            | false, _ -> ()

            // An exception escaping a user callback on the finalizer thread is fatal.
            try
                notifications.Callback ()
            with _ ->
                ()

// Keep the weak handle itself alive for as long as there is a registration.
// Otherwise its finalizer can run before the tracker's, losing cleanup for live tables.
type private Binding<'Key, 'Value when 'Value : not struct> =
    | ExplicitNull
    | Weak of
        target : WeakReference<'Value> *
        registration : LinkedListNode<'Key> *
        handle : WeakReference<LinkedList<'Key>>

type private Entry<'Key, 'Value when 'Value : not struct> =
    {
        // Use the key owned by the dictionary, even when replace was passed an equal copy.
        Key : 'Key
        mutable Binding : Binding<'Key, 'Value>
    }

/// <summary>
/// A dictionary with strong keys and weak values. Serialize access to the table.
/// </summary>
/// <remarks>
/// Keys must be non-null and have stable hash codes and equality under the default .NET
/// comparer. A key that references its own value keeps that value alive.
/// Keep a strong reference to the whole value for as long as you need it. Holding
/// just one of its fields may allow the value to be collected.
/// <para>
/// After collection, <c>find</c> returns <c>None</c>. Call
/// <c>WeakHashTable.reclaimSpaceForKeysWithUnusedData table</c> periodically to
/// remove the keys whose cleanup notifications have arrived. An explicitly stored
/// null is a live binding and stays present until removed, replaced or cleared.
/// </para>
/// </remarks>
type WeakHashTable<'Key, 'Value when 'Key : equality and 'Value : not struct> =
    private
        {
            EntryByKey : Dictionary<'Key, Entry<'Key, 'Value>>
            mutable ActiveKeyAccesses : int
            Notifications : Notifications<'Key>
            WeakNotifications : WeakReference<Notifications<'Key>>
            CleanupTable : ConditionalWeakTable<'Value, CleanupTracker<'Key, 'Value>>
        }

/// Visitor for a WeakHashTable, intended for use with WeakHashTableCrate.
type WeakHashTableEval<'ret> =
    /// Specifies the action to be taken when this visitor is applied to a WeakHashTableCrate.
    abstract Eval<'a, 'b when 'a : equality and 'b : not struct> : WeakHashTable<'a, 'b> -> 'ret

/// A WeakHashTable with its type parameters hidden. Visit it with a WeakHashTableEval.
type WeakHashTableCrate =
    /// Apply the given visitor to the WeakHashTable contained within this WeakHashTableCrate.
    abstract Apply<'ret> : WeakHashTableEval<'ret> -> 'ret

/// A WeakHashTable with its type parameters hidden. Visit it with a WeakHashTableEval.
[<RequireQualifiedAccess>]
module WeakHashTableCrate =
    /// Hide the type parameter of the input.
    let make<'k, 'v when 'k : equality and 'v : not struct> (c : WeakHashTable<'k, 'v>) : WeakHashTableCrate =
        { new WeakHashTableCrate with
            member _.Apply e = e.Eval c
        }

[<RequireQualifiedAccess>]
module WeakHashTable =
    /// Creates a new weak hash table. A key's hash and equality methods may read
    /// other bindings, but attempting to change bindings or reclaim space in the
    /// same table from those methods raises InvalidOperationException.
    let create<'Key, 'Value when 'Key : equality and 'Value : not struct>
        (initialCapacity : int option)
        : WeakHashTable<'Key, 'Value>
        =
        let notifications =
            {
                Pending = ConcurrentQueue ()
                Callback = ignore
            }

        {
            EntryByKey = Dictionary (defaultArg initialCapacity 0)
            ActiveKeyAccesses = 0
            Notifications = notifications
            WeakNotifications = WeakReference<_> notifications
            CleanupTable = ConditionalWeakTable ()
        }

    /// Registers a callback for collection of each distinct non-null value object.
    /// Sharing one object across keys produces one notification. Storing a resurrected
    /// object starts a new lifetime. A notification can arrive after removal,
    /// replacement or clear. Keep the table alive to receive it.
    ///
    /// The callback runs on the finalizer thread. Signal the owning thread and return
    /// promptly. Do not access the table here, even to reclaim space. Exceptions from
    /// the callback are ignored to protect the finalizer thread.
    let setRunWhenUnusedData<'Key, 'Value when 'Key : equality and 'Value : not struct>
        (t : WeakHashTable<'Key, 'Value>)
        (threadSafeF : unit -> unit)
        : unit
        =
        t.Notifications.Callback <- threadSafeF

    let private detach binding =
        match binding with
        | ExplicitNull -> ()
        | Weak (_, node, _) -> node.List.Remove node

    // Even a read can invoke a key's GetHashCode or Equals. Allow nested reads,
    // but keep writes out until the dictionary and registration agree again.
    let private checkCanWrite (t : WeakHashTable<'Key, 'Value>) =
        if Volatile.Read &t.ActiveKeyAccesses <> 0 then
            invalidOp "A key's hash or equality method cannot modify this table."

    // Pass the key explicitly so no closure captures it, including in Debug.
    let inline private withKey (t : WeakHashTable<'Key, 'Value>) (key : 'Key) action =
        // Concurrent readers can finish in either order. This guards callbacks only,
        // so callers must still serialize writes against all other operations.
        Interlocked.Increment &t.ActiveKeyAccesses |> ignore

        try
            action t.EntryByKey key
        finally
            Interlocked.Decrement &t.ActiveKeyAccesses |> ignore

    /// Removes the binding and cancels any queued cleanup for this key.
    let remove<'Key, 'Value when 'Key : equality and 'Value : not struct>
        (t : WeakHashTable<'Key, 'Value>)
        (key : 'Key)
        : unit
        =
        checkCanWrite t

        withKey
            t
            key
            (fun entries key ->
                match entries.TryGetValue key with
                | false, _ -> ()
                | true, entry ->
                    // Complete all user-defined hashing and equality before touching the registration.
                    if entries.Remove key then
                        detach entry.Binding
            )

    /// Clears all bindings, including registrations awaiting reclamation.
    let clear<'Key, 'Value when 'Key : equality and 'Value : not struct> (t : WeakHashTable<'Key, 'Value>) : unit =
        checkCanWrite t

        for entry in t.EntryByKey.Values do
            detach entry.Binding

        t.EntryByKey.Clear ()
        // The pending groups are empty now. Do not keep their storage until a later reclaim.
        while t.Notifications.Pending.TryDequeue () |> fst do
            ()

    /// Reclaims slots whose values have been collected. Run this on the owning thread,
    /// never from the callback registered by setRunWhenUnusedData.
    /// If a key's hash or equality method tries to change bindings or reclaim this table
    /// recursively, the nested operation raises InvalidOperationException. If removal
    /// throws, the unfinished group remains queued for the next call.
    let reclaimSpaceForKeysWithUnusedData<'Key, 'Value when 'Key : equality and 'Value : not struct>
        (t : WeakHashTable<'Key, 'Value>)
        : unit
        =
        checkCanWrite t
        let pending = t.Notifications.Pending
        let mutable group = Unchecked.defaultof<_>

        // TryPeek can keep dequeued groups reachable through a preserved queue segment.
        // Take ownership of each group and put it back only if there is unfinished work.
        while pending.TryDequeue &group do
            try
                while group.Count > 0 do
                    let removed = withKey t group.First.Value (fun entries key -> entries.Remove key)

                    if not removed then
                        invalidOp "A registered key could not be removed. Did its hash code change?"

                    group.RemoveFirst ()
            with _ ->
                pending.Enqueue group
                reraise ()

    // Passing the out parameters explicitly avoids tuple allocations in Debug.
    let private readBinding (binding : Binding<'Key, 'Value>) =
        match binding with
        | ExplicitNull -> ValueSome Unchecked.defaultof<'Value>
        | Weak (target, _, _) ->
            let mutable value = Unchecked.defaultof<'Value>

            if target.TryGetTarget &value then
                ValueSome value
            else
                ValueNone

    let private lookup (t : WeakHashTable<'Key, 'Value>) key =
        withKey
            t
            key
            (fun entries key ->
                let mutable entry = Unchecked.defaultof<_>

                if entries.TryGetValue (key, &entry) then
                    readBinding entry.Binding
                else
                    ValueNone
            )

    /// Checks whether a live binding exists, including an explicitly stored null.
    let mem<'Key, 'Value when 'Key : equality and 'Value : not struct>
        (t : WeakHashTable<'Key, 'Value>)
        (key : 'Key)
        : bool
        =
        ValueOption.isSome (lookup t key)

    /// Checks whether the key still occupies a slot, including after collection.
    let keyIsUsingSpace<'Key, 'Value when 'Key : equality and 'Value : not struct>
        (t : WeakHashTable<'Key, 'Value>)
        (key : 'Key)
        : bool
        =
        withKey t key (fun entries key -> entries.ContainsKey key)

    /// Returns the current value, including Some null for an explicit null.
    let find<'Key, 'Value when 'Key : equality and 'Value : not struct>
        (t : WeakHashTable<'Key, 'Value>)
        (key : 'Key)
        : 'Value option
        =
        match lookup t key with
        | ValueNone -> None
        | ValueSome value -> Some value

    /// Adds or replaces a binding. A failure hashing or comparing a key leaves the
    /// previous binding and its cleanup registration intact.
    let replace<'Key, 'Value when 'Key : equality and 'Value : not struct>
        (t : WeakHashTable<'Key, 'Value>)
        (key : 'Key)
        (data : 'Value)
        : unit
        =
        checkCanWrite t

        let entry =
            withKey
                t
                key
                (fun entries key ->
                    let mutable entry = Unchecked.defaultof<_>

                    if not (entries.TryGetValue (key, &entry)) then
                        entry <-
                            {
                                Key = key
                                Binding = ExplicitNull
                            }

                        entries.Add (key, entry)

                    entry
                )

        match readBinding entry.Binding with
        | ValueSome current when Object.referenceEquals current data -> ()
        | _ ->
            let binding =
                if Object.isNull data then
                    ExplicitNull
                else
                    let tracker =
                        match t.CleanupTable.TryGetValue data with
                        | true, tracker when tracker.IsLive -> tracker
                        | found, _ ->
                            if found then
                                // The previous lifetime's registrations may already be queued.
                                t.CleanupTable.Remove data |> ignore

                            let tracker = CleanupTracker (t.WeakNotifications, data)
                            t.CleanupTable.Add (data, tracker)
                            tracker

                    let struct (node, handle) = tracker.Register entry.Key
                    Weak (tracker.Target, node, handle)

            detach entry.Binding
            entry.Binding <- binding

        // The tracker must not finalize until its registration is rooted by the table.
        GC.KeepAlive data

    /// Adds a binding or raises KeyAlreadyInUseException if a live binding already exists.
    let addThrowing<'Key, 'Value when 'Key : equality and 'Value : not struct>
        (t : WeakHashTable<'Key, 'Value>)
        (key : 'Key)
        (data : 'Value)
        : unit
        =
        checkCanWrite t

        if mem t key then
            raise (KeyAlreadyInUseException key)

        replace t key data

    /// Returns the live value or calls defaultF once on a miss. If defaultF installs a live
    /// value for this key (including null), that value wins. Otherwise stores and returns its result.
    let findOrAdd<'Key, 'Value when 'Key : equality and 'Value : not struct>
        (t : WeakHashTable<'Key, 'Value>)
        (key : 'Key)
        (defaultF : unit -> 'Value)
        : 'Value
        =
        match lookup t key with
        | ValueSome value -> value
        | ValueNone ->
            checkCanWrite t
            let candidate = defaultF ()
            // The factory can remove, reclaim or populate this key.
            match lookup t key with
            | ValueSome value -> value
            | ValueNone ->
                replace t key candidate
                candidate
