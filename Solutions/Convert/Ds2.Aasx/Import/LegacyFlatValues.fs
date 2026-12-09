module internal Ds2.Aasx.LegacyFlatValues

open System.Text.Json.Nodes
open Ds2.Core
open Ds2.Serialization
open Ds2.Aasx.AasxImportCore

// Older flat sequence packages used the CLR-style Bool case for a PLC BOOL.
let normalizeTag (tag: JsonNode) =
    if not (isNull tag) then
        let t = tag["dataType"]
        if not (isNull t) && not (isNull t["Case"]) && t["Case"].GetValue<string>() = "Bool" then
            t["Case"] <- JsonValue.Create("BOOL")

let readTag (json: string) =
    let tag = JsonNode.Parse json
    if isNull tag then None
    else
        normalizeTag tag
        Some(JsonConverter.deserialize<IOTag>(tag.ToJsonString()))

let private unsupported kind (policy: JsonNode) =
    raise (SequenceImportError($"{kind}: 현재 v1 실행 모델에 대응하지 않는 이전 신호 정책 {policy.ToJsonString()}"))

let private time (policy: JsonNode) =
    if isNull policy then None
    elif policy["Case"].GetValue<string>() = "Append" && policy["Fields"].AsArray().Count = 1 then
        Some(policy.["Fields"].[0].GetValue<int>())
    else unsupported "TimePolicy" policy

// Match the effects in the historical RuntimeSemantics implementation. Edge sensing
// and completion tied to a passive Work duration have no exact modern counterpart.
let readAction (json: string) =
    let policy = JsonNode.Parse json
    let fields = policy["Fields"]
    match policy["Case"].GetValue<string>() with
    | "Real" when not (isNull fields) && fields.AsArray().Count = 2 ->
        match fields.[0].["Case"].GetValue<string>(), time fields.[1] with
        | "Level", t -> ActionType.Normal t
        | "OneShot", t -> ActionType.Pulse t
        | "Latched", None -> ActionType.Latch
        | _ -> unsupported "ActionType" policy
    | "Virtual" when not (isNull fields) && fields.AsArray().Count > 0 ->
        if fields.AsArray().Count = 1 && isNull fields[0] then ActionType.Virtual
        else unsupported "ActionType" policy
    | _ -> JsonConverter.deserialize<ActionType> json

let readSensing (json: string) =
    let policy = JsonNode.Parse json
    let fields = policy["Fields"]
    match policy["Case"].GetValue<string>() with
    | "Real" when not (isNull fields) && fields.AsArray().Count = 2 ->
        match fields.[0].["Case"].GetValue<string>() with
        | "Level" -> SensingType.Normal (time fields[1])
        | _ -> unsupported "SensingType" policy
    | "Virtual" when not (isNull fields) && fields.AsArray().Count = 1
                     && (isNull fields[0] || fields[0] :? JsonObject) -> unsupported "SensingType" policy
    | _ -> JsonConverter.deserialize<SensingType> json
