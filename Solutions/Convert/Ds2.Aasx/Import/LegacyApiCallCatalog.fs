module internal Ds2.Aasx.LegacyApiCallCatalog

open System
open System.Collections.Generic
open System.Text.Json
open AasCore.Aas3_1
open Ds2.Core
open Ds2.Serialization
open Ds2.Aasx.AasxImportCore

let private fail location reason = raise (SequenceImportError($"{location}: {reason}"))

let private optionalField key (node: JsonElement) =
    match node.TryGetProperty(key: string) with
    | true, value when value.ValueKind <> JsonValueKind.Null -> Some value
    | _ -> None

let private jsonProperty row key =
    getProp row key |> Option.map (fun json ->
        use doc = JsonDocument.Parse(json)
        doc.RootElement.Clone())

let private requireField row key =
    getProp row key |> Option.defaultWith (fun () -> fail row.IdShort $"'{key}' 값이 없습니다.")

let private expectedKeys label allowed (node: JsonElement) =
    let seen = HashSet<string>(StringComparer.Ordinal)
    for field in node.EnumerateObject() do
        if not (List.contains field.Name allowed) then fail label $"지원하지 않는 필드 '{field.Name}'입니다."
        if not (seen.Add field.Name) then fail label $"'{field.Name}' 필드가 중복되었습니다."

let private tagType = function
    | "Boolean" -> IOTagDataType.BOOL | "String" -> IOTagDataType.STRING
    | "SByte" -> IOTagDataType.SINT | "Int16" -> IOTagDataType.INT | "Int32" -> IOTagDataType.DINT | "Int64" -> IOTagDataType.LINT
    | "Byte" -> IOTagDataType.USINT | "UInt16" -> IOTagDataType.UINT | "UInt32" -> IOTagDataType.UDINT | "UInt64" -> IOTagDataType.ULINT
    | "Single" -> IOTagDataType.REAL | "Double" -> IOTagDataType.LREAL
    | other -> fail "IOTag" $"지원하지 않는 형식 '{other}'입니다."

let private readTag (wrapper: JsonElement) =
    expectedKeys "IOTag" ["Tag"] wrapper
    let source = wrapper.GetProperty("Tag")
    expectedKeys "IOTag.Tag" ["$type"; "Name"; "Address"; "Description"; "Value"] source
    let name = source.GetProperty("Name").GetString()
    let plcAddress = source.GetProperty("Address").GetString()
    let description = optionalField "Description" source |> Option.map _.GetString() |> Option.defaultValue ""
    let tag = IOTag(name, plcAddress, description)
    let kind = source.GetProperty("$type").GetString()
    tag.DataType <- tagType kind
    optionalField "Value" source |> Option.iter (fun wrapper ->
        expectedKeys "IOTag.Value" ["$tv"] wrapper
        let value = wrapper.GetProperty("$tv")
        expectedKeys "IOTag.Value.$tv" ["$type"; "v"] value
        if value.GetProperty("$type").GetString() <> kind then fail "IOTag" "태그와 기본값의 형식이 다릅니다."
        tag.DefaultValue <- optionalField "v" value |> Option.map (fun item -> box (item.Clone())))
    tag

let private legacySpec (spec: JsonElement) =
    expectedKeys "ValueSpec" ["$type"; "Value"] spec
    let original = spec.GetProperty("Value")
    expectedKeys "ValueSpec.Value" ["Case"; "Fields"] original
    let value = original.GetRawText()
    match tagType (spec.GetProperty("$type").GetString()) with
    | IOTagDataType.BOOL -> JsonConverter.deserialize<ValueSpec<bool>> value |> BoolValue
    | IOTagDataType.SINT -> JsonConverter.deserialize<ValueSpec<sbyte>> value |> Int8Value
    | IOTagDataType.INT -> JsonConverter.deserialize<ValueSpec<int16>> value |> Int16Value
    | IOTagDataType.DINT -> JsonConverter.deserialize<ValueSpec<int>> value |> Int32Value
    | IOTagDataType.LINT -> JsonConverter.deserialize<ValueSpec<int64>> value |> Int64Value
    | IOTagDataType.USINT -> JsonConverter.deserialize<ValueSpec<byte>> value |> UInt8Value
    | IOTagDataType.UINT -> JsonConverter.deserialize<ValueSpec<uint16>> value |> UInt16Value
    | IOTagDataType.UDINT -> JsonConverter.deserialize<ValueSpec<uint32>> value |> UInt32Value
    | IOTagDataType.ULINT -> JsonConverter.deserialize<ValueSpec<uint64>> value |> UInt64Value
    | IOTagDataType.REAL -> JsonConverter.deserialize<ValueSpec<float32>> value |> Float32Value
    | IOTagDataType.LREAL -> JsonConverter.deserialize<ValueSpec<float>> value |> Float64Value
    | IOTagDataType.STRING -> JsonConverter.deserialize<ValueSpec<string>> value |> StringValue

let private readEntry row =
    let name = requireField row "Name"
    let seen = HashSet<string>(StringComparer.Ordinal)
    for part in row.Value do
        if not (part :? Property) || not (List.contains part.IdShort ["Name"; "Guid"; "Properties"; "IOTags"]) then
            fail $"ApiCall '{name}'" $"지원하지 않는 항목 '{part.IdShort}'입니다."
        if not (seen.Add part.IdShort) then fail $"ApiCall '{name}'" $"'{part.IdShort}' 항목이 중복되었습니다."
    let entry = ApiCall(name)
    entry.Id <- Guid.Parse(requireField row "Guid")
    jsonProperty row "Properties" |> Option.iter (fun props ->
        expectedKeys $"ApiCall '{name}'" ["ApiDef"] props
        entry.ApiDefId <- optionalField "ApiDef" props |> Option.map _.GetGuid())
    jsonProperty row "IOTags" |> Option.iter (fun tags ->
        expectedKeys $"ApiCall '{name}'" ["InTag"; "OutTag"] tags
        entry.InTag <- optionalField "InTag" tags |> Option.map readTag
        entry.OutTag <- optionalField "OutTag" tags |> Option.map readTag)
    entry

/// Pascal-case archives stored I/O definitions once per system and per-use value
/// specifications on the Call. The current store shares bindings with the same ID.
let restore (systemSmc: SubmodelElementCollection) (system: DsSystem) (calls: Call list) =
    let label = $"System '{system.Name}' ApiCalls"
    try
        let catalog = Dictionary<Guid, ApiCall>()
        for row in getChildSmlSmcs systemSmc "ApiCalls" do
            let entry = readEntry row
            if not (catalog.TryAdd(entry.Id, entry)) then fail label $"중복 API 호출 GUID {entry.Id}."
        let used = HashSet<Guid>()
        let variants = Dictionary<Guid * ValueSpec * ValueSpec, ApiCall>()
        let firstDirectUse = HashSet<Guid>()
        let derived = HashSet<Guid>()
        let resolve (call: Call) key index isGuard (item: JsonElement) =
            expectedKeys $"Call {call.Id}/{key}" ["Guid"; "InputSpec"; "OutputSpec"] item
            let id = item.GetProperty("Guid").GetGuid()
            let entry =
                match catalog.TryGetValue(id) with
                | false, _ -> fail label $"Call {call.Id}에서 참조한 API 호출 {id}을 찾을 수 없습니다."
                | true, value -> value
            used.Add(id) |> ignore
            let read key = optionalField key item |> Option.map legacySpec |> Option.defaultValue UndefinedValue
            let input, output = read "InputSpec", read "OutputSpec"
            let variant = id, input, output
            if not isGuard && variants.ContainsKey variant then variants.[variant]
            else
                // Condition occurrences already keep independent specs in SDF.
                // Direct Calls share an indexed object, so different specs require
                // distinct native binding IDs linked back to the original catalog.
                let ac = ApiCall(entry.Name)
                ac.Id <- id
                ac.InTag <- entry.InTag
                ac.OutTag <- entry.OutTag
                ac.ApiDefId <- entry.ApiDefId
                ac.InputSpec <- input
                ac.OutputSpec <- output
                if not isGuard then
                    if not (firstDirectUse.Add id) then
                        ac.Id <- LegacyGuards.derivedId call.Id $"{key}/{index}/{id:D}"
                        if catalog.ContainsKey ac.Id || not (derived.Add ac.Id) then
                            fail label $"API 호출 식별자가 충돌했습니다: {ac.Id}."
                        ac.LegacyCatalogId <- Some id
                    variants.Add(variant, ac)
                ac
        let byId = calls |> Seq.map (fun c -> c.Id, c) |> dict
        for work in getChildSmlSmcs systemSmc "Works" do
            for row in getChildSmlSmcs work "Calls" do
                let call = byId.[Guid.Parse(requireField row "Guid")]
                let refs = jsonProperty row "Properties" |> Option.bind (optionalField "ApiCalls")
                for items in Option.toList refs do
                    if call.ApiCalls.Count <> 0 then fail label $"Call {call.Id}에 두 가지 API 목록이 동시에 있습니다."
                    items.EnumerateArray() |> Seq.iteri (fun i item -> call.ApiCalls.Add(resolve call "ApiCalls" i false item))
                for key, kind in ["ActiveTriggers", ConditionType.SkipAction; "AutoConditions", ConditionType.AutoAux; "CommonConditions", ConditionType.ComAux] do
                    jsonProperty row key |> Option.iter (fun contents ->
                        expectedKeys key ["Conditions"] contents
                        let group = Condition()
                        group.Id <- LegacyGuards.derivedId call.Id key
                        group.Type <- Some kind
                        contents.GetProperty("Conditions").EnumerateArray()
                        |> Seq.iteri (fun i item -> group.ApiCalls.Add(resolve call key i true item))
                        call.Conditions.Add group)
                LegacyGuards.migrateSkipUnmatch call.Id call.Conditions
        let unused = ResizeArray(catalog.Values |> Seq.filter (fun ac -> not (used.Contains ac.Id)))
        if unused.Count > 0 then
            let legacy = system.LegacyProperties |> Option.defaultWith LegacySystemProperties
            legacy.UnusedApiCalls <- Some unused
            system.LegacyProperties <- Some legacy
    with
    | SequenceImportError _ -> reraise()
    | ex -> fail label ex.Message
