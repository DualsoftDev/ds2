module Ds2.Runtime.Tests.LegacyConditionTests

open System
open System.Text.Json
open Ds2.Core
open Ds2.Core.Store
open Ds2.Runtime.Engine.Core
open Ds2.TestKit.ModelBuilder
open Xunit

[<Fact>]
let ``a preserved legacy rising group cannot silently execute as a level condition`` () =
    let store = DsStore()
    let _, _, _, work = setupBasicHierarchy store
    let group = JsonSerializer.Deserialize<Condition>("{}")
    group.Type <- Some ConditionType.SkipAction
    group.LegacyGroupRising <- true
    work.Conditions.Add group

    let error = Assert.Throws<NotSupportedException>(fun () -> SimIndex.build store 10 |> ignore)
    Assert.Contains(string group.Id, error.Message)
