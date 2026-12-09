namespace Ds2.Aasx

open System
open System.Reflection
open AasCore.Aas3_1
open Ds2.Core
open Ds2.Aasx.AasxSemantics
open Ds2.Aasx.AasxFileIO
open Ds2.Core.Store

module internal AasxImportGraph =

    open AasxImportCore
    open StrictSequence

    let private restoreProperties format smc (entity: DsEntity) =
        match format with
        | CamelProperties -> LegacySequence.applyProperties smc entity
        | PascalProperties -> LegacyPascalSequence.applyProperties smc entity
        | Flat ->
            match entity with
            | :? Call as c ->
                getProp smc "CallConditions" |> Option.iter (fun old ->
                    if (getProp smc "Conditions").IsSome then
                        raise (SequenceImportError($"Call {c.Id}: Conditions와 CallConditions가 함께 저장되어 있습니다."))
                    c.Conditions <- LegacySequence.restoreConditions c.Id old)
                if getProp smc "Interlocked" |> Option.exists System.Boolean.Parse then
                    raise (SequenceImportError($"Call {c.Id}: 이전 Interlocked 동작을 복원할 수 없습니다."))
            | :? ApiDef as a ->
                let oldAction = getProp smc "ApiDefActionType"
                let push = getProp smc "IsPush" |> Option.map System.Boolean.Parse
                let restore action =
                    if (getProp smc "ActionType").IsSome && a.ActionType <> action then
                        raise (SequenceImportError($"API {a.Id}: 이전 ActionType 설정과 현재 값이 다릅니다."))
                    a.ActionType <- action
                match oldAction, push with
                | Some json, flag ->
                    let action = System.Text.Json.Nodes.JsonNode.Parse(json)
                    if action["Case"].GetValue<string>() <> "Normal" || flag = Some true then
                        raise (SequenceImportError($"API {a.Id}: 지원하지 않는 이전 ApiDefActionType {json}"))
                    restore (ActionType.Normal None)
                | None, Some true -> restore ActionType.Latch
                | _ -> ()
            | _ -> ()
        | _ -> ()

    let private setPropsFromAasxFields<'T> (smc: SubmodelElementCollection) (entity: 'T) =
        let entityType = entity.GetType()
        let rec getAllProperties (t: Type) =
            seq {
                yield! t.GetProperties(BindingFlags.Public ||| BindingFlags.Instance ||| BindingFlags.DeclaredOnly)
                if t.BaseType <> null && t.BaseType <> typeof<obj> then
                    yield! getAllProperties t.BaseType
            }

        let props = getAllProperties entityType |> Seq.toArray
        props
        |> Seq.distinctBy (fun p -> p.Name)
        |> Seq.toArray
        |> Array.iter (fun prop ->
            match prop.GetCustomAttribute<AasxFieldAttribute>(true) |> box with
                | null -> ()
                | :? AasxFieldAttribute as attr when not attr.Skip ->
                    // 특수 타입 처리
                    if prop.PropertyType = typeof<Xywh option> then
                        fromJsonProp<Xywh option> smc attr.FieldName
                        |> Option.flatten
                        |> Option.iter (fun pos -> prop.SetValue(entity, Some pos))
                    elif prop.PropertyType = typeof<TimeSpan option> then
                        getProp smc attr.FieldName
                        |> Option.bind tryParseIsoDuration
                        |> Option.iter (fun d -> prop.SetValue(entity, Some d))
                    elif prop.PropertyType = typeof<ResizeArray<Condition>> then
                        fromJsonProp<ResizeArray<Condition>> smc attr.FieldName
                        |> Option.iter (fun ccs -> prop.SetValue(entity, ccs))
                    elif prop.PropertyType = typeof<ResizeArray<TokenSpec>> then
                        fromJsonProp<ResizeArray<TokenSpec>> smc attr.FieldName
                        |> Option.iter (fun ts -> prop.SetValue(entity, ts))
                    elif prop.PropertyType = typeof<IOTag option> then
                        getProp smc attr.FieldName |> Option.map LegacyFlatValues.readTag
                        |> Option.iter (fun t -> prop.SetValue(entity, t))
                    elif prop.PropertyType = typeof<LegacyProjectExportProperties option> then
                        getProp smc attr.FieldName
                        |> Option.iter (fun json ->
                            let legacy = Ds2.Serialization.JsonConverter.deserialize<LegacyProjectExportProperties> json
                            prop.SetValue(entity, Some legacy))
                    elif prop.PropertyType = typeof<LegacySystemProperties option> then
                        getProp smc attr.FieldName |> Option.iter (fun json ->
                            prop.SetValue(entity, Some(Ds2.Serialization.JsonConverter.deserialize<LegacySystemProperties> json)))
                    elif prop.PropertyType = typeof<LegacyWorkProperties option> then
                        getProp smc attr.FieldName |> Option.iter (fun json ->
                            prop.SetValue(entity, Some(Ds2.Serialization.JsonConverter.deserialize<LegacyWorkProperties> json)))
                    elif prop.PropertyType = typeof<ContactKind> then
                        getProp smc attr.FieldName
                        |> Option.iter (fun text -> prop.SetValue(entity, Enum.Parse<ContactKind>(text)))
                    elif prop.PropertyType = typeof<ValueSpec> then
                        fromJsonProp<ValueSpec> smc attr.FieldName
                        |> Option.iter (fun s -> prop.SetValue(entity, s))
                    elif prop.PropertyType = typeof<DateTimeOffset> then
                        getProp smc attr.FieldName
                        |> Option.iter (fun dtStr ->
                            match DateTimeOffset.TryParse(dtStr) with
                            | true, dt -> prop.SetValue(entity, dt)
                            | _ -> ())
                    elif prop.PropertyType = typeof<TokenRole> then
                        getProp smc attr.FieldName
                        |> Option.iter (fun s ->
                            match System.Int32.TryParse(s) with
                            | true, v -> prop.SetValue(entity, enum<TokenRole> v)
                            | _ -> ())
                    elif prop.PropertyType = typeof<Status4> then
                        getProp smc attr.FieldName
                        |> Option.iter (fun s -> prop.SetValue(entity, parseStatus4 s))
                    elif prop.PropertyType = typeof<SequenceLabel> then
                        getProp smc attr.FieldName
                        |> Option.iter (fun s -> prop.SetValue(entity, parseSequenceLabel s))
                    elif prop.PropertyType = typeof<ArrowType> then
                        getProp smc attr.FieldName
                        |> Option.iter (fun s -> prop.SetValue(entity, parseArrowType s))
                    elif prop.PropertyType = typeof<ActionType> then
                        getProp smc attr.FieldName |> Option.map LegacyFlatValues.readAction
                        |> Option.iter (fun at -> prop.SetValue(entity, at))
                    elif prop.PropertyType = typeof<SensingType> then
                        getProp smc attr.FieldName |> Option.map LegacyFlatValues.readSensing
                        |> Option.iter (fun st -> prop.SetValue(entity, st))
                    elif prop.PropertyType = typeof<bool> then
                        getProp smc attr.FieldName
                        |> Option.iter (fun s ->
                            match System.Boolean.TryParse(s) with
                            | true, b -> prop.SetValue(entity, b)
                            | _ -> ())
                    else
                        // 기본 문자열/GUID 처리
                        let value = getProp smc attr.FieldName
                        match value with
                        | None -> ()
                        | Some str ->
                            if prop.PropertyType = typeof<Guid> then
                                match Guid.TryParse(str) with
                                | true, g -> prop.SetValue(entity, g)
                                | _ -> ()
                            elif prop.PropertyType = typeof<string> then
                                prop.SetValue(entity, str)
                            elif prop.PropertyType = typeof<string option> then
                                let optValue = if String.IsNullOrEmpty str then None else Some str
                                prop.SetValue(entity, optValue)
                            elif prop.PropertyType = typeof<Guid option> then
                                match Guid.TryParse(str) with
                                | true, g -> prop.SetValue(entity, Some g)
                                | _ -> ()
                | _ -> ())

    let smcToApiCall (smc: SubmodelElementCollection) : ApiCall option =
        try
            let apiCall = ApiCall("")
            setPropsFromAasxFields smc apiCall
            Some apiCall
        with ex -> log.Warn($"smcToApiCall 실패: {ex.Message}", ex); None

    let smcToCall legacy (smc: SubmodelElementCollection) (workId: Guid) : Call option =
        try
            let call = Call("", "", workId)
            setPropsFromAasxFields smc call
            let apiCalls = getChildSmlSmcs smc ApiCalls_ |> List.choose smcToApiCall
            if not apiCalls.IsEmpty then
                call.ApiCalls <- ResizeArray(apiCalls)
            elif legacy = CamelProperties then
                call.ApiCalls <- Ds2.Serialization.JsonConverter.deserialize<ResizeArray<ApiCall>> (LegacySequence.requiredProperty smc ApiCalls_)
            else
                fromJsonProp<ResizeArray<ApiCall>> smc ApiCalls_ |> Option.iter (fun acs -> call.ApiCalls <- acs)
            restoreProperties legacy smc call
            Some call
        with
        | SequenceImportError _ -> reraise()
        | ex -> log.Warn($"smcToCall 실패: {ex.Message}", ex); None

    let smcToWork legacy
        (smc: SubmodelElementCollection)
        : (Work * Call list * ArrowBetweenCalls list) option =
        try
            let tryParseGuid (s: string) = match Guid.TryParse(s) with true, v -> Some v | _ -> None
            match getProp smc FlowGuid_ |> Option.bind tryParseGuid with
            | None ->
                let workGuid = getProp smc "Guid" |> Option.defaultValue "<missing>"
                let workName = getProp smc "Name" |> Option.defaultValue "<missing>"
                log.Error($"AASX import failed: Work FlowGuid missing or invalid (WorkGuid={workGuid}, WorkName={workName}).")
                None
            | Some flowId ->
                let work = Work("", "", flowId)
                setPropsFromAasxFields smc work
                restoreProperties legacy smc work
                let calls = parseStrictList work.Name "Call" (getChildSmlSmcs smc Calls_) (fun c -> smcToCall legacy c work.Id)
                let arrows = parseStrictList work.Name "Arrow" (getChildSmlSmcs smc Arrows_) (fun a -> smcToArrowCall a work.Id)
                Option.map2 (fun cs edges -> work, cs, edges) calls arrows
        with
        | SequenceImportError _ -> reraise()
        | ex -> log.Warn($"smcToWork 실패: {ex.Message}", ex); None

    let smcToFlow legacy (smc: SubmodelElementCollection) (systemId: Guid) : Flow option =
        try
            let flow = Flow("", systemId)
            setPropsFromAasxFields smc flow
            restoreProperties legacy smc flow
            Some flow
        with
        | SequenceImportError _ -> reraise()
        | ex -> log.Warn($"smcToFlow 실패: {ex.Message}", ex); None

    let smcToApiDef legacy (smc: SubmodelElementCollection) (systemId: Guid) : ApiDef option =
        try
            let apiDef = ApiDef("", systemId)
            setPropsFromAasxFields smc apiDef
            restoreProperties legacy smc apiDef
            Some apiDef
        with
        | SequenceImportError _ -> reraise()
        | ex -> log.Warn($"smcToApiDef 실패: {ex.Message}", ex); None

    let smcToSystem legacy (smc: SubmodelElementCollection)
        : (DsSystem * Flow list * Work list * Call list * ArrowBetweenCalls list * ArrowBetweenWorks list * ApiDef list) option =
        try
            let system = DsSystem("")
            setPropsFromAasxFields smc system
            restoreProperties legacy smc system
            if String.IsNullOrEmpty(system.Name) && system.Id = Guid.Empty then
                log.Error($"AASX import failed: System entry missing Name and Guid ({describeSmc smc}).")
                None
            else
                let systemLabel = $"System '{system.Name}' ({system.Id})"

                match parseStrictList systemLabel "Flow" (getChildSmlSmcs smc Flows_) (fun f -> smcToFlow legacy f system.Id) with
                | None -> None
                | Some flows ->
                    match parseStrictList systemLabel "Work" (getChildSmlSmcs smc Works_) (smcToWork legacy) with
                    | None -> None
                    | Some workResults ->
                        let works      = workResults |> List.map     (fun (w, _, _)   -> w)
                        let calls      = workResults |> List.collect (fun (_, cs, _)  -> cs)
                        if legacy = PascalProperties then LegacyApiCallCatalog.restore smc system calls
                        let arrowCalls = workResults |> List.collect (fun (_, _, acs) -> acs)

                        match parseStrictList systemLabel "ArrowBetweenWorks" (getChildSmlSmcs smc Arrows_) (fun a -> smcToArrowWork a system.Id) with
                        | None -> None
                        | Some arrowWorks ->
                            match parseStrictList systemLabel "ApiDef" (getChildSmlSmcs smc ApiDefs_) (fun a -> smcToApiDef legacy a system.Id) with
                            | None -> None
                            | Some apiDefs ->
                                let flowIds = flows |> List.map (fun f -> f.Id) |> Set.ofList
                                let workIds = works |> List.map (fun w -> w.Id) |> Set.ofList
                                let callIds = calls |> List.map (fun c -> c.Id) |> Set.ofList

                                match works |> List.tryFind (fun w -> not (Set.contains w.ParentId flowIds)) with
                                | Some invalidWork ->
                                    log.Error($"AASX import failed: Work '{invalidWork.Name}' ({invalidWork.Id}) references missing Flow ({invalidWork.ParentId}) in {systemLabel}.")
                                    None
                                | None ->
                                    match arrowCalls |> List.tryFind (fun a -> not (Set.contains a.ParentId workIds && Set.contains a.SourceId callIds && Set.contains a.TargetId callIds)) with
                                    | Some invalidArrowCall ->
                                        log.Error($"AASX import failed: ArrowBetweenCalls ({invalidArrowCall.Id}) has invalid references in {systemLabel}. ParentWork={invalidArrowCall.ParentId}, SourceCall={invalidArrowCall.SourceId}, TargetCall={invalidArrowCall.TargetId}.")
                                        None
                                    | None ->
                                        match arrowWorks |> List.tryFind (fun a -> a.ParentId <> system.Id || not (Set.contains a.SourceId workIds && Set.contains a.TargetId workIds)) with
                                        | Some invalidArrowWork ->
                                            log.Error($"AASX import failed: ArrowBetweenWorks ({invalidArrowWork.Id}) has invalid references in {systemLabel}. ParentSystem={invalidArrowWork.ParentId}, SourceWork={invalidArrowWork.SourceId}, TargetWork={invalidArrowWork.TargetId}.")
                                            None
                                        | None ->
                                            Some (system, flows, works, calls, arrowCalls, arrowWorks, apiDefs)
        with
        | SequenceImportError _ -> reraise()
        | ex -> log.Warn($"smcToSystem 실패: {ex.Message}", ex); None

    /// AASX import 가 *DirectWrite* 로 Core Add* 의 invariant 가드를 우회하므로,
    /// populateStore 진입에서 system 단위로 *Core 와 동일한 invariant* 를 사전 검증.
    /// `Ds2.Core.Store.ImportValidator` (Mermaid/CSV 의 ImportPlan 도 같은 헬퍼 사용) 위임 — single source of truth.
    let private validateSystemForImport
        (store: DsStore)
        (project: Project)
        (system: DsSystem)
        (flows: Flow list)
        (works: Work list)
        (apiDefs: ApiDef list)
        : string option =
        // 1. System 자체 invariant (이름 빈/공백 + project 내 중복)
        match ImportValidator.validateSystem store (Some project.Id) system with
        | Some reason -> Some reason
        | None ->
            // 2. Intra-system Flow / Work / ApiDef 이름 invariant — populate 전이라 store 의존 못 함, 직접 검사.
            let intraDupFlow =
                flows
                |> List.groupBy (fun f -> f.Name)
                |> List.tryFind (fun (_, lst) -> lst.Length > 1)
            let intraEmptyName =
                (flows |> List.exists (fun f -> System.String.IsNullOrWhiteSpace f.Name)) ||
                (works |> List.exists (fun w -> System.String.IsNullOrWhiteSpace w.LocalName)) ||
                (apiDefs |> List.exists (fun d -> System.String.IsNullOrWhiteSpace d.Name))
            let intraDupApiDef =
                apiDefs
                |> List.groupBy (fun d -> d.Name)
                |> List.tryFind (fun (_, lst) -> lst.Length > 1)
            match intraDupFlow, intraEmptyName, intraDupApiDef with
            | Some (name, _), _, _ -> Some $"System '{system.Name}' 안 Flow 이름 '{name}' 중복"
            | _, true, _ -> Some $"System '{system.Name}' 안에 빈 이름 entity 존재"
            | _, _, Some (name, _) -> Some $"System '{system.Name}' 안 ApiDef 이름 '{name}' 중복"
            | _ -> None

    let populateStore
        (legacy: bool)
        (store: DsStore)
        (project: Project)
        (isActive: bool)
        (systemResults: (DsSystem * Flow list * Work list * Call list * ArrowBetweenCalls list * ArrowBetweenWorks list * ApiDef list) list) =
        systemResults
        |> List.iter (fun (system, flows, works, calls, arrowCalls, arrowWorks, apiDefs) ->
            // 사용자 우려 fix: AASX import 가 Core Add* 우회 → invariant 가드 자체 적용.
            // 위반 system 은 skip + log. 외부 파일이 깨졌어도 valid 한 system 만 import.
            match validateSystemForImport store project system flows works apiDefs with
            | Some reason when legacy -> raise (SequenceImportError reason)
            | Some reason ->
                log.Warn($"AASX import — System '{system.Name}' 가 invariant 위반으로 skip: {reason}")
            | None ->
            store.DirectWrite(store.Systems, system)
            if isActive then
                project.ActiveSystemIds.Add(system.Id) |> ignore
            else
                project.PassiveSystemIds.Add(system.Id) |> ignore

            flows |> List.iter (fun f -> store.DirectWrite(store.Flows, f))

            let rec registerConditionApiCalls (cond: Condition) =
                cond.ApiCalls
                |> Seq.filter (fun apiCall -> not (store.ApiCalls.ContainsKey(apiCall.Id)))
                |> Seq.iter (fun apiCall -> store.DirectWrite(store.ApiCalls, apiCall))
                cond.Children |> Seq.iter registerConditionApiCalls

            // Work 도 Conditions 컬렉션을 가지므로 같이 ApiCall 등록.
            works |> List.iter (fun w ->
                store.DirectWrite(store.Works, w)
                w.Conditions |> Seq.iter registerConditionApiCalls)

            calls |> List.iter (fun call ->
                store.DirectWrite(store.Calls, call)
                // Call 내부 ApiCalls 등록
                call.ApiCalls |> Seq.iter (fun apiCall -> store.DirectWrite(store.ApiCalls, apiCall))
                call.Conditions |> Seq.iter registerConditionApiCalls)
            arrowCalls |> List.iter (fun a -> store.DirectWrite(store.ArrowCalls, a))
            arrowWorks |> List.iter (fun a -> store.DirectWrite(store.ArrowWorks, a))
            apiDefs    |> List.iter (fun d -> store.DirectWrite(store.ApiDefs, d)))

    let parseSystemsStrict legacy
        (ownerLabel: string)
        (systemSmcs: SubmodelElementCollection list)
        : (DsSystem * Flow list * Work list * Call list * ArrowBetweenCalls list * ArrowBetweenWorks list * ApiDef list) list option =
        parseStrictList ownerLabel "System" systemSmcs (smcToSystem legacy)

    let private hasDeviceRelativePath (smc: SubmodelElementCollection) : bool =
        getProp smc DeviceRelativePath_ |> Option.isSome

    let private isValidRelativePath (path: string) : bool =
        not (System.String.IsNullOrWhiteSpace path)
        && not (System.IO.Path.IsPathRooted path)
        && not (path.Contains "..")

    let private loadExternalDevice strict (mainDir: string) (smc: SubmodelElementCollection)
        : (DsSystem * Flow list * Work list * Call list * ArrowBetweenCalls list * ArrowBetweenWorks list * ApiDef list) option =
        let relPath = getProp smc DeviceRelativePath_ |> Option.defaultValue ""
        let deviceName = getProp smc DeviceName_ |> Option.defaultValue "<unknown>"
        let expected = getProp smc DeviceGuid_ |> Option.bind tryParseGuid
        if not (isValidRelativePath relPath) then
            raise (SequenceImportError($"Device '{deviceName}': 잘못된 상대경로 '{relPath}'."))
        else
            let fullPath = System.IO.Path.Combine(mainDir, relPath)
            if not (System.IO.File.Exists fullPath) then
                raise (SequenceImportError($"Device '{deviceName}': 참조된 AASX 파일 '{relPath}'이 없습니다."))
            else
                match readEnvironment fullPath with
                | None ->
                    raise (SequenceImportError($"Device '{deviceName}': 참조된 AASX 파일 '{relPath}'을 읽을 수 없습니다."))
                | Some env ->
                    if env.Submodels = null then
                        raise (SequenceImportError($"Device '{deviceName}': '{relPath}'에 서브모델이 없습니다."))
                    else
                        env.Submodels
                        |> Seq.tryPick (fun sm ->
                            let legacyModel = sm.IdShort = LegacySubmodelIdShort
                            if sm.IdShort = SubmodelModelIdShort || legacyModel then
                                if strict then StrictSequence.validateProject sm
                                sm.SubmodelElements
                                |> Seq.tryPick (function
                                    | :? SubmodelElementCollection as pSmc ->
                                        let legacy = propertyFormat sm.IdShort pSmc
                                        let systemSmcs = getChildSmlSmcs pSmc ActiveSystems_
                                        match parseSystemsStrict legacy $"Device '{deviceName}'" systemSmcs with
                                        | Some [((system, _, _, _, _, _, _) as device)] when expected = Some system.Id -> Some device
                                        | _ -> None
                                    | _ -> None)
                            else None)
                        |> Option.orElseWith (fun () ->
                            raise (SequenceImportError($"Device '{deviceName}': '{relPath}'에서 참조된 DeviceGuid에 맞는 장치를 읽을 수 없습니다.")))

    let submodelToProjectStore strict (sm: ISubmodel) (mainDir: string option) : (Project * DsStore) option =
        try
            if strict then StrictSequence.validateProject sm
            if sm = null || sm.SubmodelElements = null || sm.SubmodelElements.Count = 0 then
                None
            else
                sm.SubmodelElements
                |> Seq.tryPick (function
                    | :? SubmodelElementCollection as pSmc ->
                        let project = Project("")
                        setPropsFromAasxFields pSmc project
                        let legacy = propertyFormat sm.IdShort pSmc
                        restoreProperties legacy pSmc project

                        match parseSystemsStrict legacy $"Project '{project.Name}' ActiveSystems" (getChildSmlSmcs pSmc ActiveSystems_) with
                        | None -> None
                        | Some activeSystems ->
                            let deviceList =
                                if sm.IdShort = LegacySubmodelIdShort && not (pSmc.Value |> Seq.exists (fun x -> x.IdShort = DeviceReferences_))
                                then "PassiveSystems"
                                else DeviceReferences_
                            let deviceRefSmcs = getChildSmlSmcs pSmc deviceList

                            // 외부 참조 모드: DeviceRelativePath가 있고 mainDir가 있으면 외부 로드
                            let passiveSystems =
                                parseStrictList project.Name "DeviceReference" deviceRefSmcs (fun ref ->
                                    if hasDeviceRelativePath ref then mainDir |> Option.bind (fun dir -> loadExternalDevice strict dir ref)
                                    else smcToSystem legacy ref)

                            match passiveSystems with
                            | None -> None
                            | Some ps ->
                                let store = DsStore()
                                store.DirectWrite(store.Projects, project)
                                populateStore (strict || legacy = CamelProperties || legacy = PascalProperties) store project true activeSystems
                                populateStore (strict || legacy = CamelProperties || legacy = PascalProperties) store project false ps
                                if strict then StrictSequence.validateCatalogs legacy pSmc store
                                Some (project, store)
                    | _ -> None)
        with
        | SequenceImportError _ -> reraise()
        | ex -> log.Warn($"submodelToProjectStore failed: {ex.Message}", ex); None

    let tryGetSmcChild (smc: SubmodelElementCollection) (idShort: string) : SubmodelElementCollection option =
        if smc.Value = null then None
        else
            smc.Value |> Seq.tryPick (function
                | :? SubmodelElementCollection as c when c.IdShort = idShort -> Some c
                | _ -> None)

    let getAnyStringValue (smc: SubmodelElementCollection) (idShort: string) : string =
        if smc.Value = null then ""
        else
            smc.Value |> Seq.tryPick (fun elem ->
                if elem.IdShort <> idShort then None
                else
                    match elem with
                    | :? Property as p -> if p.Value = null then Some "" else Some p.Value
                    | :? MultiLanguageProperty as mlp ->
                        if mlp.Value = null || mlp.Value.Count = 0 then Some ""
                        else Some (mlp.Value.[0].Text)
                    | _ -> None)
            |> Option.defaultValue ""

    /// idShort 후보 리스트를 차례로 시도해 첫 매치 반환. 임포트 시 IDTA 버전별 idShort 변경 흡수용.
    /// 예: getAnyStringValueAlt smc [ "DocumentIdentifier"; "ValueId" ]  // v2.0 우선, v1.x fallback
    let getAnyStringValueAlt (smc: SubmodelElementCollection) (candidates: string list) : string =
        candidates
        |> List.tryPick (fun idShort ->
            let v = getAnyStringValue smc idShort
            if String.IsNullOrEmpty v then None else Some v)
        |> Option.defaultValue ""

    /// File element 의 Value (경로) 읽기. Property 도 호환 (구버전 / 단순 문자열 저장).
    let getFileOrStringValue (smc: SubmodelElementCollection) (idShort: string) : string =
        if smc.Value = null then ""
        else
            smc.Value |> Seq.tryPick (fun elem ->
                if elem.IdShort <> idShort then None
                else
                    match elem with
                    | :? File as f -> if isNull f.Value then Some "" else Some f.Value
                    | :? Property as p -> if isNull p.Value then Some "" else Some p.Value
                    | _ -> None)
            |> Option.defaultValue ""
