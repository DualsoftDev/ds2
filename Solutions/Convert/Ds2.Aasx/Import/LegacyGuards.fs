module internal Ds2.Aasx.LegacyGuards

open System
open System.Security.Cryptography
open System.Text
open Ds2.Core

// The earlier format did not assign IDs to individual conditions or to
// per-use overrides of its shared API definitions. New v1 records require them.
let derivedId (owner: Guid) (key: string) =
    let digest = SHA256.HashData(Encoding.UTF8.GetBytes($"v1-aasx/{owner:D}/{key}"))
    Guid(ReadOnlySpan(digest, 0, 16))

/// Before 68e80d03 a SkipUnmatch was the negation of ALL top-level prerequisites.
/// An absent guard never skipped, while explicit empty AND/OR groups evaluated as constants.
let migrateSkipUnmatch owner (conditions: ResizeArray<Condition>) =
    let rec retainEmpty (group: Condition) =
        if group.ApiCalls.Count = 0 && group.Children.Count = 0 then group.LegacyEvaluateEmpty <- true
        group.Children |> Seq.iter retainEmpty
    conditions |> Seq.iter retainEmpty
    let skip c = (c: Condition).Type = Some ConditionType.SkipAction
    match conditions |> Seq.filter skip |> Seq.toList with
    | [] -> ()
    | [group] -> group.IsInverted <- not group.IsInverted
    | groups ->
        let first = conditions.FindIndex(Predicate skip)
        let wrapper = Condition()
        wrapper.Id <- derivedId owner "SkipUnmatch/groups"
        wrapper.Type <- Some ConditionType.SkipAction
        wrapper.IsInverted <- true
        wrapper.Children.AddRange(groups)
        conditions.RemoveAll(Predicate skip) |> ignore
        conditions.Insert(first, wrapper)
