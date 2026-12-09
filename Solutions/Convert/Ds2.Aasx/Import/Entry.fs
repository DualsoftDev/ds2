namespace Ds2.Aasx

open System
open System.IO
open AasCore.Aas3_1
open Ds2.Core
open Ds2.Aasx.AasxSemantics
open Ds2.Aasx.AasxFileIO
open Ds2.Core.Store

module AasxImporter =

    open AasxImportCore
    open AasxImportGraph
    open AasxImportMetadata
    open AasxImportTechnicalData
    open AasxImportStandardSubmodels
    open FieldValidation

    /// 표준 서브모델 (AID / AIMC / OperationalData) 을 project 필드로 복원.
    /// 세 서브모델 모두 Provenance §C · Qualifier(dualsoft:origin) + Extension(auto-suppressed) 파싱.
    let private importStandardSubmodels (env: Environment) (store: DsStore) (project: Project) : unit =
        let findSm (idShort: string) =
            env.Submodels
            |> Seq.tryPick (function
                | :? Submodel as sm when sm.IdShort = idShort -> Some sm
                | _ -> None)
        let tryImport idShort importer =
            findSm idShort
            |> Option.iter (fun sm ->
                try importer sm
                with ex ->
                    // 구버전/외부 AASX의 부분적으로 다른 표준 서브모델 구조가
                    // SequenceModel 전체 로드를 막지 않도록 해당 부가 모델만 건너뛴다.
                    log.Warn($"Standard submodel '{idShort}' import skipped: {ex.Message}", ex))

        // AID 의 소유는 store (Project 엔티티에서 분리 — DsStore.AssetInterfaces 주석 참조).
        // AASX wire format 은 그대로 프로젝트당 Submodel 1개다.
        tryImport AidSubmodelIdShort (fun sm ->
            store.SetAssetInterfaces(project.Id, submodelToAid sm))
        tryImport AimcSubmodelIdShort (fun sm ->
            project.AssetInterfacesMapping <- Some (submodelToAimc sm))
        tryImport OperationalDataSubmodelIdShort (fun sm ->
            project.OperationalDataDef <- Some (submodelToOperationalData sm))

    let private importDomainSubmodel (sm: Submodel) (store: DsStore) (_project: Project) (submodelType: SubmodelType) : unit =
        if sm.SubmodelElements = null then ()
        else
            // SequenceSimulation 서브모델 한정 — top-level SimulationResult SMC 가 있으면
            // Project.SimulationResult 로 흡수 (이전엔 TechnicalData.SimulationResult).
            if submodelType = SequenceSimulation then
                trySimulationResultFromSequenceSimulation sm
                |> Option.iter (fun s -> _project.SimulationResult <- Some s)
            sm.SubmodelElements
            |> Seq.tryPick (function
                | :? SubmodelElementCollection as smc when smc.IdShort = "SystemProperties" -> Some smc
                | _ -> None)
            |> Option.iter (fun systemPropsContainer ->
                if systemPropsContainer.Value <> null then
                    systemPropsContainer.Value
                    |> Seq.choose (function :? SubmodelElementCollection as smc -> Some smc | _ -> None)
                    |> Seq.iter (fun systemSmc ->
                        extractGuidFromIdShort systemSmc.IdShort
                        |> Option.bind (fun systemId -> store.Systems.TryGetValue(systemId) |> function true, sys -> Some sys | _ -> None)
                        |> Option.iter (fun system ->
                            PropertyConversion.importSystemProperty submodelType systemSmc system.Properties
                            match submodelType with
                            | SequenceLogging ->
                                let policies = signalPoliciesFromSystemProperties systemSmc
                                if not policies.IsEmpty then
                                    let logging =
                                        match system.GetLoggingProperties() with
                                        | Some properties -> properties
                                        | None ->
                                            let properties = LoggingSystemProperties()
                                            system.SetLoggingProperties properties
                                            properties
                                    logging.SignalPolicies.Clear()
                                    logging.SignalPolicies.AddRange policies
                            | SequenceControl ->
                                let (presets, legacySysBase, legacyFlowBase, _legacyDeviceTemplates) = smcToControlIoConfig systemSmc
                                let hasData =
                                    presets.Count > 0 ||
                                    not (String.IsNullOrEmpty legacySysBase) ||
                                    not (String.IsNullOrEmpty legacyFlowBase)
                                if hasData then
                                    if system.GetControlProperties().IsNone then
                                        system.SetControlProperties(ControlSystemProperties())
                                    let cp = system.GetControlProperties().Value
                                    for kv in presets do cp.FBTagMapPresets.[kv.Key] <- kv.Value
                                    // 레거시 IoSystemBase → FBTagMapPreset.BaseAddresses 이식
                                    if not (String.IsNullOrEmpty legacySysBase) then
                                        ControlIoLegacyMigration.applySystemBaseToPresets cp.FBTagMapPresets legacySysBase |> ignore
                                    // 레거시 IoFlowBase → Flow 별 BaseAddressOverride 이식
                                    if not (String.IsNullOrEmpty legacyFlowBase) then
                                        let flowMap = ControlIoLegacyMigration.parseFlowBase legacyFlowBase
                                        for flow in store.Flows.Values do
                                            match flowMap.TryGetValue flow.Name with
                                            | true, baseSet ->
                                                let cfp =
                                                    match flow.GetControlProperties() with
                                                    | Some c -> c
                                                    | None ->
                                                        let c = ControlFlowProperties()
                                                        flow.SetControlProperties c
                                                        c
                                                cfp.BaseAddressOverride <- Some baseSet
                                            | _ -> ()
                                    // IoDeviceTemplates 는 신 모델에서 FBTagMapPreset.FBTagMapTemplate 으로 대체되며
                                    // 자동 이식이 어렵기 때문에 로그만 남기고 무시.
                            | _ -> ())))

            sm.SubmodelElements
            |> Seq.tryPick (function
                | :? SubmodelElementCollection as smc when smc.IdShort = "FlowProperties" -> Some smc
                | _ -> None)
            |> Option.iter (fun flowPropsContainer ->
                if flowPropsContainer.Value <> null then
                    flowPropsContainer.Value
                    |> Seq.choose (function :? SubmodelElementCollection as smc -> Some smc | _ -> None)
                    |> Seq.iter (fun flowSmc ->
                        extractGuidFromIdShort flowSmc.IdShort
                        |> Option.bind (fun flowId -> store.Flows.TryGetValue(flowId) |> function true, flow -> Some flow | _ -> None)
                        |> Option.iter (fun flow ->
                            PropertyConversion.importFlowProperty submodelType flowSmc flow.Properties)))

            sm.SubmodelElements
            |> Seq.tryPick (function
                | :? SubmodelElementCollection as smc when smc.IdShort = "WorkProperties" -> Some smc
                | _ -> None)
            |> Option.iter (fun workPropsContainer ->
                if workPropsContainer.Value <> null then
                    workPropsContainer.Value
                    |> Seq.choose (function :? SubmodelElementCollection as smc -> Some smc | _ -> None)
                    |> Seq.iter (fun workSmc ->
                        extractGuidFromIdShort workSmc.IdShort
                        |> Option.bind (fun workId -> store.Works.TryGetValue(workId) |> function true, work -> Some work | _ -> None)
                        |> Option.iter (fun work ->
                            PropertyConversion.importWorkProperty submodelType workSmc work.Properties)))

            sm.SubmodelElements
            |> Seq.tryPick (function
                | :? SubmodelElementCollection as smc when smc.IdShort = "CallProperties" -> Some smc
                | _ -> None)
            |> Option.iter (fun callPropsContainer ->
                if callPropsContainer.Value <> null then
                    callPropsContainer.Value
                    |> Seq.choose (function :? SubmodelElementCollection as smc -> Some smc | _ -> None)
                    |> Seq.iter (fun callSmc ->
                        extractGuidFromIdShort callSmc.IdShort
                        |> Option.bind (fun callId -> store.Calls.TryGetValue(callId) |> function true, call -> Some call | _ -> None)
                        |> Option.iter (fun call ->
                            PropertyConversion.importCallProperty submodelType callSmc call.Properties)))


    /// 2026-01 이전 저장본은 요소 idShort 에 고유 번호 접미사가 붙었다(Name1690, Guid2766). 지금 임포터는 정확한
    /// idShort 로 읽으므로 그런 파일은 값이 하나도 안 잡혀 "이름 없는 빈 프로젝트" 가 된다 — 조용히 열리는 대신 거절한다.
    let private isLegacySuffixedIdShortFormat (sm: ISubmodel) : bool =
        if isNull sm || isNull sm.SubmodelElements then false
        else
            sm.SubmodelElements
            |> Seq.tryPick (function :? SubmodelElementCollection as smc -> Some smc | _ -> None)
            |> Option.map (fun projectSmc ->
                if isNull projectSmc.Value then false
                else
                    let propertyIds =
                        projectSmc.Value
                        |> Seq.choose (function :? Property as p when not (isNull p.IdShort) -> Some p.IdShort | _ -> None)
                        |> List.ofSeq
                    let hasExactName = propertyIds |> List.contains "Name"
                    let hasSuffixedName =
                        propertyIds
                        |> List.exists (fun id ->
                            id.Length > 4 && id.StartsWith "Name" && id.Substring 4 |> Seq.forall Char.IsDigit)
                    (not hasExactName) && hasSuffixedName)
            |> Option.defaultValue false

    let [<Literal>] private LegacyFormatError =
        "지원하지 않는 구 포맷 AASX 입니다(요소 idShort 에 번호 접미사가 붙은 2026-01 이전 저장본).\n" +
        "그 파일을 저장한 버전의 Promaker 로 열어 .sdf 로 저장한 뒤 다시 가져오세요."

    let internal importFromAasxFile (path: string) : DsStore option =
        let mainDir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))
        readEnvironment path
        |> Option.bind (fun env ->
            if env.Submodels = null then
                log.Warn($"AASX 파싱 실패: Submodels null ({path})")
                None
            else
                let result =
                    env.Submodels
                    |> Seq.tryPick (fun sm ->
                        // SequenceModel 서브모델 찾기 (구 버전 "SequenceControlSubmodel" 이름도 받는다 — 요소 idShort 가 지금 규격일 때만)
                        if (sm.IdShort = SubmodelModelIdShort || sm.IdShort = LegacySubmodelIdShort)
                           && not (isLegacySuffixedIdShortFormat sm) then
                            submodelToProjectStore false sm (Some mainDir)
                        else None)
                match result with
                | None ->
                    let idShorts = env.Submodels |> Seq.map (fun sm -> sm.IdShort) |> Seq.toList
                    let hasLegacySuffixed =
                        env.Submodels |> Seq.exists (fun sm -> isLegacySuffixedIdShortFormat sm)
                    if hasLegacySuffixed then
                        log.Warn($"AASX import 실패: {LegacyFormatError} ({path})")
                    else
                        log.Warn($"AASX import 실패: '{SubmodelModelIdShort}' Submodel을 찾을 수 없습니다. (발견된 Submodels: {idShorts}) ({path})")
                    None
                | Some (project, store) ->
                    env.Submodels
                    |> Seq.tryFind (fun sm -> sm.IdShort = NameplateSubmodelIdShort)
                    |> Option.iter (fun sm ->
                        let np = submodelToNameplate sm
                        let isEmpty =
                            String.IsNullOrEmpty(np.ManufacturerName)
                            && String.IsNullOrEmpty(np.URIOfTheProduct)
                            && String.IsNullOrEmpty(np.SerialNumber)
                            && np.Markings.Count = 0
                        if not isEmpty then project.Nameplate <- Some np)
                    env.Submodels
                    |> Seq.tryFind (fun sm -> sm.IdShort = DocumentationSubmodelIdShort)
                    |> Option.iter (fun sm ->
                        let doc = submodelToDocumentation sm
                        if doc.Documents.Count > 0 then project.HandoverDocumentation <- Some doc)

                    env.Submodels
                    |> Seq.tryFind (fun sm -> sm.IdShort = TechnicalDataSubmodelIdShort)
                    |> Option.iter (fun sm ->
                        let td = submodelToTechnicalData sm
                        project.TechnicalData <- Some td)

                    importStandardSubmodels env store project

                    SubmodelType.AllDomains
                    |> List.iter (fun submodelType ->
                        env.Submodels
                        |> Seq.tryPick (fun sm -> if sm.IdShort = submodelType.IdShort then Some (sm :?> Submodel) else None)
                        |> Option.iter (fun sm -> importDomainSubmodel sm store project submodelType))

                    Some store)

    let private readProjectForImport strict (env: Environment) mainDir deviceSources =
        if env.Submodels = null then
            Error "AASX 파일 구조 오류:\n\nSubmodels가 없습니다."
        else
            let models =
                env.Submodels
                |> Seq.filter (fun sm -> sm.IdShort = SubmodelModelIdShort || sm.IdShort = LegacySubmodelIdShort)
                |> Seq.toList
            match models with
            | _ when strict && models.Length <> 1 ->
                Error $"AASX에 v1 시퀀스 모델이 하나 있어야 합니다. 발견된 수: {models.Length}"
            | [] ->
                log.Info($"'{SubmodelModelIdShort}' Submodel을 찾을 수 없습니다. 기본 프로젝트를 생성합니다.")
                let newProject = Project("Imported AASX")
                let newStore = DsStore()
                newStore.DirectWrite(newStore.Projects, newProject)
                let newSystem = DsSystem("NewSystem")
                newSystem.SystemType <- Some "Cylinder_1"
                newStore.DirectWrite(newStore.Systems, newSystem)
                newProject.ActiveSystemIds.Add(newSystem.Id)
                let newFlow = Flow("NewFlow", newSystem.Id)
                newStore.DirectWrite(newStore.Flows, newFlow)
                Ok (newProject, newStore)
            | _ when models |> List.exists isLegacySuffixedIdShortFormat -> Error LegacyFormatError
            | first :: _ ->
                try
                    if not (List.isEmpty deviceSources) then LegacyDeviceSources.resolve first deviceSources
                    match models |> List.tryPick (fun sm -> submodelToProjectStore strict sm (Some mainDir)) with
                    | Some result -> Ok result
                    | None -> Error $"'{first.IdShort}' 서브모델에서 DS2 프로젝트를 읽을 수 없습니다."
                with SequenceImportError message -> Error message

    let private importIntoStoreCore strict deviceSources (store: DsStore) (path: string) : Result<unit, string> =
        validateAll () |> ignore

        match readEnvironmentWithError path with
        | Error msg -> Error msg
        | Ok env ->
            let mainDir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))
            match readProjectForImport strict env mainDir deviceSources with
            | Error msg -> Error msg
            | Ok (project, imported) ->

                let entries = readAllZipEntries path |> Option.defaultValue (System.Collections.Generic.Dictionary<string, byte[]>())
                AasxProjectCache.set store project (box env) entries

                env.Submodels
                |> Seq.tryFind (fun sm -> sm.IdShort = NameplateSubmodelIdShort)
                |> Option.iter (fun sm ->
                    let np = submodelToNameplate sm
                    let isEmpty =
                        String.IsNullOrEmpty(np.ManufacturerName)
                        && String.IsNullOrEmpty(np.URIOfTheProduct)
                        && String.IsNullOrEmpty(np.SerialNumber)
                        && np.Markings.Count = 0
                    if not isEmpty then project.Nameplate <- Some np)

                env.Submodels
                |> Seq.tryFind (fun sm -> sm.IdShort = DocumentationSubmodelIdShort)
                |> Option.iter (fun sm ->
                    let doc = submodelToDocumentation sm
                    if doc.Documents.Count > 0 then project.HandoverDocumentation <- Some doc)

                env.Submodels
                |> Seq.tryFind (fun sm -> sm.IdShort = TechnicalDataSubmodelIdShort)
                |> Option.iter (fun sm ->
                    let td = submodelToTechnicalData sm
                    project.TechnicalData <- Some td)

                // AID 는 store 소유라 **`imported` 에 써야** 한다 — 아래 ReplaceStore 가 imported 의
                // 컬렉션으로 통째 교체하므로, 호출자 store 에 쓰면 그 자리에서 덮여 사라진다.
                // (Nameplate/TechnicalData 등은 project 객체 자체에 붙어 imported 와 함께 넘어간다.)
                importStandardSubmodels env imported project

                SubmodelType.AllDomains
                |> List.iter (fun submodelType ->
                    env.Submodels
                    |> Seq.tryPick (fun sm -> if sm.IdShort = submodelType.IdShort then Some (sm :?> Submodel) else None)
                    |> Option.iter (fun sm -> importDomainSubmodel sm imported project submodelType))

                store.ReplaceStore(imported)

                // 레거시 파일 복구: OriginFlowId 가 누락된 ApiCall 을 Call→Work→Flow 체인으로 자동 설정.
                // (예전 Panel.buildApiCall 경유 생성 시 해당 값이 누락되던 버그의 뒤처리)
                let healed = CallValidation.healMissingOriginFlowIds store
                if healed > 0 then
                    log.Info($"OriginFlowId 자동 복구: {healed}개 ApiCall")

                Ok ()

    let importIntoStoreWithError store path = importIntoStoreCore false [] store path

    /// Require a recognized, complete sequence model when converting a file to v1 text.
    let importSequenceModelIntoStoreWithError store path = importIntoStoreCore true [] store path

    let importSequenceWithDeviceSourcesIntoStoreWithError store path deviceSources =
        importIntoStoreCore true deviceSources store path

    let importIntoStore (store: DsStore) (path: string) : bool =
        match importIntoStoreWithError store path with
        | Ok () -> true
        | Error msg ->
            log.Warn($"AASX import failed: {msg}")
            false

    let importIntoStoreOrRaise (store: DsStore) (path: string) : unit =
        match importIntoStoreWithError store path with
        | Ok () -> ()
        | Error msg -> raise (InvalidDataException(msg))
