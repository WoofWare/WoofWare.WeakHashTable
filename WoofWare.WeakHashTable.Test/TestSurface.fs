namespace WoofWare.WeakHashTable.Test

open NUnit.Framework
open ApiSurface
open FsUnitTyped
open WoofWare.WeakHashTable

[<TestFixture>]
module TestSurface =
    let assembly =
        let x = WoofWare.WeakHashTable.WeakHashTable.create<int, int ref> None
        x.GetType().Assembly

    [<Test>]
    let ``Ensure API surface has not been modified`` () = ApiSurface.assertIdentical assembly

    // Inferred generics have the same CLR signature but cause FS0686 at these F# call sites.
    [<Test>]
    let ``WeakHashTable functions accept explicit F# type arguments`` () =
        let table = WeakHashTable.create<int, obj> None
        let value = obj ()
        WeakHashTable.setRunWhenUnusedData<int, obj> table ignore
        WeakHashTable.addThrowing<int, obj> table 1 value
        WeakHashTable.find<int, obj> table 1 |> shouldEqual (Some value)
        WeakHashTable.replace<int, obj> table 1 (null : obj)
        WeakHashTable.mem<int, obj> table 1 |> shouldEqual true
        WeakHashTable.remove<int, obj> table 1
        WeakHashTable.keyIsUsingSpace<int, obj> table 1 |> shouldEqual false
        WeakHashTable.findOrAdd<int, obj> table 1 (fun () -> value) |> shouldEqual value
        WeakHashTable.reclaimSpaceForKeysWithUnusedData<int, obj> table
        WeakHashTable.clear<int, obj> table

    [<Test ; Explicit>]
    let ``Update API surface`` () =
        ApiSurface.writeAssemblyBaseline assembly

    [<Test>]
    let ``Ensure public API is fully documented`` () =
        DocCoverage.assertFullyDocumented assembly

    [<Test>]
    // https://github.com/nunit/nunit3-vs-adapter/issues/876
    let ``EnsureVersionIsMonotonic`` () =
        MonotonicVersion.validate assembly "WoofWare.WeakHashTable"
