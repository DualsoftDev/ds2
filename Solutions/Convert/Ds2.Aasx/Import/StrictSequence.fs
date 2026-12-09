module internal Ds2.Aasx.StrictSequence

open System
open System.Collections.Generic
open AasCore.Aas3_1
open Ds2.Core
open Ds2.Core.Store
open Ds2.Serialization
open Ds2.Aasx.AasxImportCore
open Ds2.Aasx.AasxSemantics

let private fail location problem =
    raise (SequenceImportError($"{location}: {problem}"))

type PropertyFormat = Flat | CamelProperties | PascalProperties | UnknownProperties

let propertyFormat modelId project =
    if modelId <> LegacySubmodelIdShort || (getProp project "Properties").IsNone then Flat
    elif LegacySequence.isPropertyBagFormat project then CamelProperties
    elif LegacyPascalSequence.isPropertyBagFormat project then PascalProperties
    else UnknownProperties

let private identity (location: string) (node: SubmodelElementCollection) =
    match getProp node "Guid" |> Option.bind tryParseGuid with
    | Some id when id <> Guid.Empty -> id
    | _ -> fail location "Guid가 없거나 올바르지 않습니다."

let private children location name (node: SubmodelElementCollection) =
    let elements =
        if isNull node.Value then []
        else node.Value |> Seq.filter (fun x -> x.IdShort = name) |> Seq.toList
    match elements with
    | [ (:? SubmodelElementList as list) ] ->
        if isNull list.Value then []
        else
            list.Value
            |> Seq.map (function
                | :? SubmodelElementCollection as item -> item
                | _ -> fail $"{location}/{name}" "목록에 지원하지 않는 요소가 있습니다.")
            |> Seq.toList
    | _ -> fail $"{location}/{name}" "목록이 없거나 형식이 올바르지 않습니다."

let private hasChild name (node: SubmodelElementCollection) =
    not (isNull node.Value) && (node.Value |> Seq.exists (fun e -> e.IdShort = name))

let private knownLists location expected (node: SubmodelElementCollection) =
    if not (isNull node.Value) then
        for element in node.Value do
            match element with
            | :? SubmodelElementList as list when not (List.contains list.IdShort expected) ->
                fail location $"지원하지 않는 시퀀스 목록 '{list.IdShort}'입니다."
            | _ -> ()

let private json<'T> location name node =
    getProp node name
    |> Option.iter (fun value ->
        try JsonConverter.deserialize<'T> value |> ignore
        with ex -> fail (location + "/" + name) ex.Message)

let private validateApiCall location node =
    identity location node |> ignore
    for field in ["InTag"; "OutTag"] do
        getProp node field |> Option.iter (fun s -> LegacyFlatValues.readTag s |> ignore)
    json<ValueSpec> location "InputSpec" node
    json<ValueSpec> location "OutputSpec" node

/// Check structure before reading. The editor can tolerate partial files, but conversion
/// must distinguish an explicitly empty list from an unknown/missing graph layout.
let validateProject (sm: ISubmodel) =
    let project =
        match (if isNull sm.SubmodelElements then [] else Seq.toList sm.SubmodelElements) with
        | [ (:? SubmodelElementCollection as p) ] -> p
        | _ -> fail sm.IdShort "프로젝트 컬렉션이 하나 있어야 합니다."
    let projectName = getProp project "Name" |> Option.defaultValue ""
    if String.IsNullOrWhiteSpace projectName ||
       (project.IdShort <> "Project" && (sm.IdShort <> LegacySubmodelIdShort || project.IdShort <> projectName)) then
        fail sm.IdShort $"프로젝트 컬렉션을 인식할 수 없습니다 ({project.IdShort})."
    identity "Project" project |> ignore
    let definitions = HashSet<string * Guid>()
    let unique kind location node =
        let id = identity location node
        if not (definitions.Add((kind, id))) then fail location $"{kind} Guid '{id}'가 중복됩니다."
    let format = propertyFormat sm.IdShort project
    if format = UnknownProperties then fail "Project/Properties" "지원하지 않는 구형 시퀀스 속성 형식입니다."
    if format = Flat && not (hasChild "TokenSpecs" project || hasChild "DateTime" project) then
        fail "Project" "시퀀스 프로젝트의 저장 형식을 인식할 수 없습니다."
    let oldCamel = format = CamelProperties
    json<ResizeArray<TokenSpec>> "Project" "TokenSpecs" project
    // Current AASX omits empty lists. The camel-case property-bag writer emits
    // explicit empty lists. Reject unexpected list names in both formats.
    let entries location key node =
        if oldCamel || hasChild key node then children location key node else []
    let passiveName =
        if sm.IdShort = LegacySubmodelIdShort && hasChild "PassiveSystems" project then "PassiveSystems"
        else DeviceReferences_
    let validateSystems location systems =
        for (system: SubmodelElementCollection) in systems do
            if hasChild DeviceRelativePath_ system then
                if getProp system DeviceGuid_ |> Option.bind tryParseGuid |> Option.forall ((=) Guid.Empty) then
                    fail location "장치 참조의 DeviceGuid가 없거나 올바르지 않습니다."
            elif hasChild DeviceGuid_ system then
                let deviceName = getProp system DeviceName_ |> Option.defaultValue "?"
                let deviceId = getProp system DeviceGuid_ |> Option.defaultValue "?"
                fail location $"외부 장치 '{deviceName}' ({deviceId})의 모델이나 DeviceRelativePath가 없습니다."
            else
                let label = location + "/" + (getProp system "Name" |> Option.defaultValue "?")
                unique "System" label system
                knownLists label [Flows_; Works_; Arrows_; ApiDefs_; ApiCalls_; "ReferencedApiDefs"; DeviceReferences_] system
                for key in [Flows_; Works_; Arrows_] do
                    for entry in entries label key system do
                        let entryLabel = label + "/" + key + "/" + (getProp entry "Name" |> Option.defaultValue "?")
                        unique key entryLabel entry
                        if key = Works_ then
                            json<Xywh option> entryLabel "Position" entry
                            json<ResizeArray<Condition>> entryLabel "Conditions" entry
                            knownLists entryLabel [Calls_; Arrows_] entry
                            for childKey in [Calls_; Arrows_] do
                                for child in entries entryLabel childKey entry do
                                    unique ("Work/" + childKey) (entryLabel + "/" + childKey) child
                                    if childKey = Calls_ then
                                        json<Xywh option> (entryLabel + "/Calls") "Position" child
                                        json<ResizeArray<Condition>> (entryLabel + "/Calls") "Conditions" child
                                        knownLists (entryLabel + "/Calls") [ApiCalls_] child
                                        if sm.IdShort = SubmodelModelIdShort && hasChild ApiCalls_ child then
                                            for api in children (entryLabel + "/Calls") ApiCalls_ child do validateApiCall (entryLabel + "/ApiCalls") api
                for key in [ApiDefs_; "ReferencedApiDefs"] do
                    if hasChild key system then
                        for entry in children label key system do
                            if key = ApiDefs_ then unique key (label + "/" + key) entry
                            else identity (label + "/" + key) entry |> ignore
                            let policy field read =
                                getProp entry field |> Option.iter (fun s ->
                                    try read s
                                    with ex -> fail (label + "/" + (getProp entry "Name" |> Option.defaultValue "?") + "/" + field) ex.Message)
                            policy "ActionType" (LegacyFlatValues.readAction >> ignore)
                            policy "SensingType" (LegacyFlatValues.readSensing >> ignore)
    knownLists "Project" [ActiveSystems_; passiveName] project
    validateSystems ActiveSystems_ (entries "Project" ActiveSystems_ project)
    validateSystems passiveName (entries "Project" passiveName project)

/// These system-wide catalogs duplicate definitions owned by a device and API
/// bindings owned by a Call. An entry with no owner cannot be recreated from
/// a sequence graph; report its source ID rather than dropping it.
let validateCatalogs format project (store: DsStore) =
    for system in getChildSmlSmcs project ActiveSystems_ do
        let owner = getProp system "Name" |> Option.defaultValue "?"
        for definition in getChildSmlSmcs system "ReferencedApiDefs" do
            let id = getProp definition "Guid" |> Option.bind tryParseGuid
            if id |> Option.forall (store.ApiDefs.ContainsKey >> not) then
                let name = getProp definition "Name" |> Option.defaultValue "?"
                fail $"{owner}/ReferencedApiDefs" $"원본 장치에 API '{name}' ({id}) 정의가 없습니다."
        if format = CamelProperties then
            for entry in getChildSmlSmcs system ApiCalls_ do
                let id = getProp entry "Guid" |> Option.bind tryParseGuid
                if id |> Option.forall (store.ApiCalls.ContainsKey >> not) then
                    let name = getProp entry "Name" |> Option.defaultValue "?"
                    fail $"{owner}/ApiCalls" $"Call 또는 조건에서 API 호출 '{name}' ({id})을 찾을 수 없습니다."
