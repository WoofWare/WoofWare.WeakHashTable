namespace WoofWare.WeakHashTable

open System

[<RequireQualifiedAccess>]
module internal Object =

    let isNull<'a when 'a : not struct> (x : 'a) =
        // fsharpanalyzer: ignore-line-next WOOF-REFEQUALS
        Object.ReferenceEquals (x, (null : obj))
