module internal Ds2.Text.Ds2TextModelValidation

open System
open System.Collections.Generic
open System.IO
open Ds2.Core
open Ds2.Core.Store

/// Validate links before publishing a native-model file. The Studio reader also validates
/// these references, including bindings on condition occurrences outside the ApiCall index.
let validate (store: DsStore) projectId =
    if store.Projects.Count <> 1 || not (store.Projects.ContainsKey projectId) then
        invalidArg (nameof projectId) "모델 내보내기에는 단일 프로젝트가 필요합니다."

    let invalid message = raise (InvalidDataException(message: string))
    let target field (table: Dictionary<Guid, 'T>) id =
        if not (table.ContainsKey id) then invalid $"'{field}'에서 참조하는 항목을 찾을 수 없습니다: {id}"
    let ids = HashSet<Guid>()
    let rows (table: Dictionary<Guid, 'T>) (check: 'T -> unit) =
        for KeyValue(id, value) in table do
            let entity = value :> DsEntity
            if id = Guid.Empty || id <> entity.Id || not (ids.Add id) then
                invalid $"잘못되거나 중복된 모델 식별자입니다: {id}"
            if isNull entity.Name then invalid $"모델 항목의 이름이 null입니다: {id}"
            check value

    let bindings (items: ResizeArray<ApiCall>) =
        for binding in items do
            if binding.Id = Guid.Empty || isNull binding.Name then invalid "잘못된 ApiCall 식별자 또는 이름입니다."
            binding.ApiDefId |> Option.iter (target "ApiCall.ApiDefId" store.ApiDefs)
            binding.OriginFlowId |> Option.iter (target "ApiCall.OriginFlowId" store.Flows)
            for tag in [ binding.InTag; binding.OutTag ] |> List.choose id do
                if isNull tag.Address then invalid $"PLC 주소가 null입니다: {binding.Id}"

    let rec conditions (items: ResizeArray<Condition>) =
        for condition in items do
            if condition.Id = Guid.Empty then invalid "조건 식별자가 비어 있습니다."
            bindings condition.ApiCalls
            conditions condition.Children

    rows store.Projects (fun project ->
        for id in Seq.append project.ActiveSystemIds project.PassiveSystemIds do
            target "Project.SystemIds" store.Systems id)
    // A v1 standalone device package uses its System GUID for the enclosing Project.
    // Project and System references always name their target table.
    ids.Remove(projectId) |> ignore
    rows store.Systems (fun system ->
        system.LegacyProperties |> Option.bind _.UnusedApiCalls |> Option.iter bindings)
    ids.Add(projectId) |> ignore
    rows store.Flows (fun flow -> target "Flow.ParentId" store.Systems flow.ParentId)
    rows store.Works (fun work ->
        target "Work.ParentId" store.Flows work.ParentId
        work.ReferenceOf |> Option.iter (target "Work.ReferenceOf" store.Works)
        conditions work.Conditions)
    rows store.Calls (fun call ->
        target "Call.ParentId" store.Works call.ParentId
        call.ReferenceOf |> Option.iter (target "Call.ReferenceOf" store.Calls)
        if isNull call.DevicesAlias || isNull call.ApiName then invalid $"Call 이름이 null입니다: {call.Id}"
        bindings call.ApiCalls
        conditions call.Conditions)
    rows store.ApiDefs (fun api ->
        target "ApiDef.ParentId" store.Systems api.ParentId
        api.TxGuid |> Option.iter (target "ApiDef.TxGuid" store.Works)
        api.RxGuid |> Option.iter (target "ApiDef.RxGuid" store.Works))
    let arrow parents endpoints (value: DsArrow) =
        target "Arrow.ParentId" parents value.ParentId
        target "Arrow.SourceId" endpoints value.SourceId
        target "Arrow.TargetId" endpoints value.TargetId
    rows store.ArrowWorks (arrow store.Systems store.Works)
    rows store.ArrowCalls (arrow store.Works store.Calls)
    for KeyValue(owner, _) in store.AssetInterfaces do
        target "AssetInterfaces.ProjectId" store.Projects owner
