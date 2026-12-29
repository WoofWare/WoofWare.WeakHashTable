# WoofWare.WeakHashTable

[![NuGet version](https://img.shields.io/nuget/v/WoofWare.WeakHashTable.svg?style=flat-square)](https://www.nuget.org/packages/WoofWare.WeakHashTable)
[![GitHub Actions status](https://github.com/WoofWare/WoofWare.WeakHashTable/actions/workflows/ci.yaml/badge.svg)](https://github.com/WoofWare/WoofWare.WeakHashTable/actions?query=branch%3Amain)
[![License file](https://img.shields.io/github/license/WoofWare/WoofWare.WeakHashTable)](https://github.com/WoofWare/WoofWare.WeakHashTable/blob/main/LICENCE.md)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="logos/dark.svg">
  <source media="(prefers-color-scheme: light)" srcset="logos/light.svg">
  <img alt="Project logo: minimalistic face of a cartoon Shiba Inu; its right-hand side is fading into dashed lines and vanishing in the breeze." src="logos/light.svg" width="300">
</picture>

This F# port of [Jane Street’s weak hash table](https://github.com/janestreet/core_kernel/tree/774a6821b14cbcdcde02cbbca1984ea32bf06184/weak_hashtbl) holds keys strongly and values weakly.
Use it to share objects while callers still need them and allow the garbage collector to free them afterwards.

## Using the table

```fsharp
open System
open WoofWare.WeakHashTable

let buffers = WeakHashTable.create<string, byte array> None
let getBuffer name =
    WeakHashTable.findOrAdd buffers name (fun () -> Array.zeroCreate<byte> 4096)

let buffer = getBuffer "scratch"
let sameBuffer = getBuffer "scratch"
assert (Object.ReferenceEquals(buffer, sameBuffer))
GC.KeepAlive buffer

// Run periodically on the thread that owns the table.
WeakHashTable.reclaimSpaceForKeysWithUnusedData buffers
```

Keep a strong reference to the whole value while you need it.
Keeping only one field of a record alive can allow the record itself to disappear.
After collection, `find` returns `None` and `mem` returns `false`.
The key still occupies space until the finalizer has queued its cleanup and you reclaim it.
An explicit null (including F# `None` as a stored option) stays live and `find` returns `Some null` for a stored null.

`findOrAdd` calls the factory once on a miss. A stored null counts as a hit.
When the factory returns, `findOrAdd` checks the key again.
If the factory left a live value under that key (including null), `findOrAdd` returns that value.
Otherwise it stores and returns the factory result.
If the factory throws, the exception propagates and any changes the factory made to the table remain in effect.

Keys use the default .NET equality comparer. They must be non-null and keep stable equality and hash codes while stored.
A key that references its own value will keep that value alive.

Serialize access to the table.
The optional `setRunWhenUnusedData` callback runs on the finalizer thread, once per distinct collected value object, even if several keys shared it.
It can run after `remove`, `replace` or `clear`. Keep the table alive to receive notifications.
Use the callback to signal the owner and return promptly. Calling table operations from the callback can corrupt the table.

## Status

The original tests have been ported. This library has seen no production use. Caveat emptor.

# Licence

This is a derivative work of [core_kernel](https://github.com/janestreet/core_kernel/tree/774a6821b14cbcdcde02cbbca1984ea32bf06184), used under the MIT licence.
A copy of that licence is at [LICENCE_janestreet.md](https://github.com/WoofWare/WoofWare.WeakHashTable/blob/main/LICENCE_janestreet.md).
All glory to Jane Street.

WoofWare.WeakHashTable is licenced to you under the MIT licence.
A copy of that licence is at [LICENCE.md](https://github.com/WoofWare/WoofWare.WeakHashTable/blob/main/LICENCE.md).
