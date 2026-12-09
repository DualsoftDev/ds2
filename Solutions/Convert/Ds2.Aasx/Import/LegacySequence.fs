module internal Ds2.Aasx.LegacySequence

open System
open System.Text.Json
open AasCore.Aas3_1
open Ds2.Core
open Ds2.Serialization
open Ds2.Aasx.AasxImportCore

// The SequenceControlSubmodel exporter used by bUiwang wrote per-entity
// camel-case JSON in a single Properties element, before the domain submodels.
let private field name (obj: JsonElement) =
    match obj.TryGetProperty(name: string) with
    | true, value when value.ValueKind <> JsonValueKind.Null -> Some value
    | _ -> None

let private read<'T> (value: JsonElement) =
    JsonConverter.deserialize<'T> (value.GetRawText())

let private checkFields context allowed (obj: JsonElement) =
    let seen = Collections.Generic.HashSet<string>(StringComparer.Ordinal)
    for item in obj.EnumerateObject() do
        if not (seen.Add item.Name) || not (List.contains item.Name allowed) then
            raise (SequenceImportError($"{context}: 알 수 없거나 중복된 속성 '{item.Name}'입니다."))

let requiredProperty smc name =
    getProp smc name
    |> Option.defaultWith (fun () ->
        raise (SequenceImportError($"bUiwang {smc.IdShort}: '{name}' 값이 없습니다.")))

// Older exporters also used SequenceControlSubmodel, with different JSON shapes
// (e.g. a string ExternalStart). bUiwang always serialized this bool, even false.
let isPropertyBagFormat projectSmc =
    getProp projectSmc "Properties"
    |> Option.exists (fun json ->
        use doc = JsonDocument.Parse(json)
        doc.RootElement.ValueKind = JsonValueKind.Object
        && ((field "splitDeviceAasx" doc.RootElement
             |> Option.exists (fun e -> e.ValueKind = JsonValueKind.True || e.ValueKind = JsonValueKind.False))
            || ((doc.RootElement.EnumerateObject() |> Seq.forall (fun p ->
                    List.contains p.Name ["iriPrefix"; "globalAssetId"; "author"; "version"; "dateTime"; "description"])) &&
                // Earlier camel-case projects could have metadata but no split flag.
                // Match entity fields too: PascalCase Work.ExternalStart is a signal name.
                (["ActiveSystems"; "PassiveSystems"; "DeviceReferences"]
                 |> List.collect (getChildSmlSmcs projectSmc)
                 |> List.exists (fun system ->
                     let hasProperty fieldName (node: SubmodelElementCollection) =
                         getProp node "Properties" |> Option.exists (fun text ->
                             use data = JsonDocument.Parse(text)
                             data.RootElement.ValueKind = JsonValueKind.Object && (field fieldName data.RootElement).IsSome)
                     (getChildSmlSmcs system "Works" |> List.exists (hasProperty "externalStart"))
                     || (getChildSmlSmcs system "ApiDefs" |> List.exists (hasProperty "isPush")))))))

let restoreConditions owner json =
    use doc = JsonDocument.Parse(json: string)
    let mutable oldGuard = false
    let mutable currentGuard = false
    let rec condition (node: JsonElement) =
        checkFields "CallConditions" ["id"; "type"; "conditions"; "children"; "isOR"; "isRising"; "isInverted"] node
        let result = Condition()
        result.Id <- node.GetProperty("id").GetGuid()
        result.Type <- field "type" node |> Option.map read<ConditionType>
        result.IsOR <- node.GetProperty("isOR").GetBoolean()
        for leaf in node.GetProperty("conditions").EnumerateArray() do
            let binding = System.Text.Json.Nodes.JsonNode.Parse(leaf.GetRawText())
            LegacyFlatValues.normalizeTag binding["inTag"]
            LegacyFlatValues.normalizeTag binding["outTag"]
            result.ApiCalls.Add(JsonConverter.deserialize<ApiCall>(binding.ToJsonString()))
        for child in node.GetProperty("children").EnumerateArray() do
            result.Children.Add(condition child)
        match field "isRising" node, field "isInverted" node with
        | Some _, None -> oldGuard <- true
        | None, Some inverted -> currentGuard <- true; result.IsInverted <- inverted.GetBoolean()
        | _ -> raise (SequenceImportError("CallConditions: 조건의 이전/현재 판정 방식을 식별할 수 없습니다."))
        if field "isRising" node |> Option.exists _.GetBoolean() then
            if result.ApiCalls.Count = 1 && result.Children.Count = 0 && result.ApiCalls.[0].ContactKind = ContactKind.NoContact then
                result.ApiCalls.[0].ContactKind <- ContactKind.RisingPulse
            else
                result.LegacyGroupRising <- true
        result
    let groups = ResizeArray(doc.RootElement.EnumerateArray() |> Seq.map condition)
    if oldGuard && currentGuard then raise (SequenceImportError("CallConditions: 한 조건 목록에 서로 다른 판정 방식이 섞여 있습니다."))
    if oldGuard then LegacyGuards.migrateSkipUnmatch owner groups
    groups

let applyProperties smc (entity: DsEntity) =
    match getProp smc "Properties" with
    | None -> raise (SequenceImportError($"bUiwang {smc.IdShort}: 'Properties' 값이 없습니다."))
    | Some json ->
        use doc = JsonDocument.Parse(json)
        let root = doc.RootElement
        let prop name = field name root
        let fields names = checkFields $"{entity.GetType().Name}/{entity.Name}/Properties" ("description" :: names) root
        match entity with
        | :? Project as p ->
            fields ["author"; "version"; "dateTime"; "iriPrefix"; "globalAssetId"; "splitDeviceAasx"; "presetSystemTypesStorage"]
            p.LegacyExportProperties <- Some(read<LegacyProjectExportProperties> root)
            prop "author" |> Option.iter (fun v -> p.Author <- v.GetString())
            prop "version" |> Option.iter (fun v -> p.Version <- v.GetString())
            p.DateTime <- prop "dateTime" |> Option.map _.GetDateTimeOffset() |> Option.defaultValue DateTimeOffset.UnixEpoch
        | :? DsSystem as s ->
            fields ["engineVersion"; "langVersion"; "author"; "dateTime"; "iri"; "systemType"]
            s.SystemType <- prop "systemType" |> Option.map _.GetString()
            if s.IRI.IsNone then s.IRI <- prop "iri" |> Option.map _.GetString()
            if ["engineVersion"; "langVersion"; "author"; "dateTime"; "iri"; "systemType"; "description"] |> List.exists (prop >> Option.isSome) then
                s.SetLoggingProperties(read<LoggingSystemProperties> root)
        | :? Flow as f ->
            fields []
            if (prop "description").IsSome then f.SetSimulationProperties(read<SimulationFlowProperties> root)
        | :? Work as w ->
            fields ["duration"; "period"; "motion"; "script"; "externalStart"; "isFinished"; "numRepeat"]
            // The scene editor renamed Work.Period to Duration (0c408f48).
            let duration = prop "duration" |> Option.map read<TimeSpan>
            let period = prop "period" |> Option.map read<TimeSpan>
            if duration.IsSome && period.IsSome && duration <> period then
                raise (SequenceImportError($"Work '{w.Name}'의 period와 duration 값이 다릅니다."))
            w.Duration <- Option.orElse period duration
            w.SetSimulationProperties(read<SimulationWorkProperties> root)
        | :? Call as c ->
            fields ["callType"; "timeout"; "sensorDelay"]
            c.SetSimulationProperties(read<SimulationCallProperties> root)
            c.Conditions <- restoreConditions c.Id (requiredProperty smc "CallConditions")
        | :? ApiDef as a ->
            fields ["isPush"; "txGuid"; "rxGuid"; "duration"; "period"]
            for timing in ["duration"; "period"] do
                if prop timing |> Option.exists (fun value -> value.GetInt32() <> 0) then
                    raise (SequenceImportError($"ApiDef '{a.Name}'의 구형 {timing} 속성은 현재 변환할 수 없습니다."))
            a.Description <- prop "description" |> Option.map _.GetString()
            a.TxGuid <- prop "txGuid" |> Option.map _.GetGuid()
            a.RxGuid <- prop "rxGuid" |> Option.map _.GetGuid()
            if prop "isPush" |> Option.exists _.GetBoolean() then a.ActionType <- ActionType.Latch
        | _ -> ()
