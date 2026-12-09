/// Resolve an old package's IRI-only device references from explicitly supplied local AASX.
module internal Ds2.Aasx.LegacyDeviceSources

open System
open System.Text.Json.Nodes
open AasCore.Aas3_1
open Ds2.Aasx.AasxFileIO
open Ds2.Aasx.AasxImportCore
open Ds2.Aasx.AasxSemantics

let private fail message = raise (SequenceImportError message)

let private guid key element =
    match getProp element key |> Option.bind tryParseGuid with
    | Some id when id <> Guid.Empty -> id
    | _ -> fail $"{element.IdShort}: '{key}' GUID가 없습니다."

let private projectRow (model: ISubmodel) =
    match Option.ofObj model.SubmodelElements |> Option.toList |> Seq.collect id |> Seq.toList with
    | [ (:? SubmodelElementCollection as row) ] -> row
    | _ -> fail $"{model.IdShort}: 프로젝트 컬렉션이 하나 있어야 합니다."

/// Mutates only the in-memory graph read for this conversion. No source path is discovered or written.
let resolve (model: ISubmodel) paths =
    let project = projectRow model
    let projectId = guid "Guid" project
    let activeIds root = getChildSmlSmcs root ActiveSystems_ |> List.map (guid "Guid") |> Set.ofList
    let format = StrictSequence.propertyFormat model.IdShort project
    let deviceList =
        project.Value
        |> Seq.tryPick (function :? SubmodelElementList as items when items.IdShort = DeviceReferences_ -> Some items | _ -> None)
        |> Option.defaultWith (fun () -> fail "외부 장치 참조 목록이 없습니다.")
    let pending =
        deviceList.Value |> Seq.indexed |> Seq.choose (function
            | index, (:? SubmodelElementCollection as row) when (getProp row DeviceGuid_).IsSome && (getProp row DeviceRelativePath_).IsNone -> Some(index,row)
            | _ -> None) |> Seq.toList
    if pending.IsEmpty then fail "장치 원본을 지정했지만 경로 없는 장치 참조가 없습니다."

    let candidates =
        paths |> List.collect (fun path ->
            let env = match readEnvironmentWithError path with Ok value -> value | Error message -> fail message
            let models = if isNull env.Submodels then [] else env.Submodels |> Seq.filter (fun sm -> sm.IdShort = model.IdShort) |> Seq.toList
            match models with
            | [sm] ->
                let root = projectRow sm
                if StrictSequence.propertyFormat sm.IdShort root <> format then fail $"{path}: 장치 원본의 시퀀스 형식이 다릅니다."
                let rootId = guid "Guid" root
                let rows =
                    if rootId = projectId then
                        getChildSmlSmcs root "PassiveSystems" @ getChildSmlSmcs root DeviceReferences_
                    else
                        match getChildSmlSmcs root ActiveSystems_ with
                        | [standalone] when guid "Guid" standalone = rootId -> [standalone]
                        | _ -> fail $"{path}: 같은 프로젝트의 장치 목록이나 단일 장치 파일이어야 합니다."
                let sameProject = rootId = projectId && activeIds root = activeIds project
                rows |> List.choose (fun r -> getProp r "Guid" |> Option.bind tryParseGuid |> Option.map (fun id -> id, (path,sameProject,r)))
            | _ -> fail $"{path}: 장치 원본에서 같은 형식의 시퀀스 모델을 하나 찾아야 합니다.")
        |> List.groupBy fst |> Map.ofList

    let snapshots =
        getChildSmlSmcs project ActiveSystems_
        |> List.collect (fun system -> getChildSmlSmcs system "ReferencedApiDefs")
        |> List.groupBy (guid "Guid") |> Map.ofList
    for index, reference in pending do
        let id = guid DeviceGuid_ reference
        let name = getProp reference DeviceName_
        let iri = getProp reference DeviceIRI_
        if name |> Option.forall String.IsNullOrWhiteSpace || iri |> Option.forall String.IsNullOrWhiteSpace then
            fail $"장치 {id}: 이름 또는 IRI가 없어 외부 원본을 확인할 수 없습니다."
        let matches =
            candidates |> Map.tryFind id
            |> Option.defaultWith (fun () -> fail $"외부 장치 {name} ({id}): 지정한 파일에 장치 원본이 없습니다.")
        let _, (_, _, first) = List.head matches
        for _, (path, sameProject, candidate) in matches do
            let candidateIri = getProp candidate "IRI"
            let definitions = getChildSmlSmcs candidate ApiDefs_
            // An embedded device could have no explicit IRI in the older source.
            // Accept it only in the same project/active systems when every API in it
            // is snapshotted by the referencing project; the values are checked below.
            let completeSnapshot = sameProject && not definitions.IsEmpty &&
                                   (definitions |> List.forall (fun api -> snapshots.ContainsKey(guid "Guid" api)))
            let iriMatches = candidateIri = iri ||
                             ((candidateIri |> Option.forall String.IsNullOrWhiteSpace) && completeSnapshot)
            if getProp candidate "Name" <> name || not iriMatches then
                fail $"{path}: 장치 {id}의 이름 또는 IRI가 참조와 다릅니다."
            if not (obj.ReferenceEquals(first,candidate) || JsonNode.DeepEquals(Jsonization.Serialize.ToJsonObject(first), Jsonization.Serialize.ToJsonObject(candidate))) then
                fail $"{path}: 같은 장치 GUID {id}의 원본들이 서로 다릅니다."
        for definition in getChildSmlSmcs first ApiDefs_ do
            let apiId = guid "Guid" definition
            for snapshot in snapshots |> Map.tryFind apiId |> Option.defaultValue [] do
                let bag node = getProp node "Properties" |> Option.map (fun text -> JsonNode.Parse(text)) |> Option.toObj
                if getProp snapshot "Name" <> getProp definition "Name" || not (JsonNode.DeepEquals(bag snapshot, bag definition)) then
                    fail $"외부 장치 {name}의 API {apiId}가 프로젝트에 보관된 정의와 다릅니다."
        if (getProp first "IRI") <> iri then
            match first.Value |> Seq.tryPick (function :? Property as p when p.IdShort = "IRI" -> Some p | _ -> None) with
            | Some p -> p.Value <- iri.Value
            | None -> first.Value.Add(Property(DataTypeDefXsd.String, idShort = "IRI", value = iri.Value))
        deviceList.Value.[index] <- first
