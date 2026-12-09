module Ds2.Aasx.Tests.LegacyAasxFormatTests

open System
open System.IO
open Xunit
open AasCore.Aas3_1
open Ds2.Aasx
open Ds2.Aasx.AasxSemantics
open Ds2.Core
open Ds2.Core.Store
open Ds2.TestKit.ModelBuilder

let private tempAasx (tag: string) =
    Path.Combine(Path.GetTempPath(), $"legacy-format-{tag}-{Guid.NewGuid():N}.aasx")

// Synthetic inline and split packages generated with the actual exporter at
// bUiwang 31fa65c0. The remote-tracking tip d4cb0238 has the same Git tree.
let private uiwangFile name = Path.Combine(__SOURCE_DIRECTORY__, "Fixtures", "bUiwang", name)

[<Theory>]
[<InlineData("Guid")>]
[<InlineData("ActiveSystems")>]
[<InlineData("Project")>]
let ``strict conversion does not invent identities or skip unknown graph layouts`` field =
    let path = tempAasx "damaged-graph"
    try
        let env = AasxFileIO.readEnvironmentOrRaise (uiwangFile "uiwang-inline.aasx")
        let sm = env.Submodels |> Seq.find (fun m -> m.IdShort = LegacySubmodelIdShort)
        let root = sm.SubmodelElements.[0] :?> SubmodelElementCollection
        if field = "Project" then root.IdShort <- "OtherProjectLayout"
        else (root.Value |> Seq.find (fun x -> x.IdShort = field)).IdShort <- "UnknownField"
        AasxFileIO.writeEnvironment env path None None
        let store = DsStore()
        let existing = addProject store "Current"
        match AasxImporter.importSequenceModelIntoStoreWithError store path with
        | Ok () -> Assert.Fail("damaged project was exported")
        | Error message -> Assert.False(String.IsNullOrWhiteSpace message)
        Assert.Same(existing, Assert.Single store.Projects.Values)
    finally
        if File.Exists path then File.Delete path

[<Theory>]
[<InlineData("DeviceReferences")>]
[<InlineData("PassiveSystems")>]
let ``early camel-case devices keep their declared latch and transmit work`` deviceList =
    let path = tempAasx "early-properties"
    try
        let env = AasxFileIO.readEnvironmentOrRaise (uiwangFile "uiwang-legacy-fields.aasx")
        let sm = env.Submodels |> Seq.find (fun model -> model.IdShort = LegacySubmodelIdShort)
        let project = sm.SubmodelElements.[0] :?> SubmodelElementCollection
        let props = project.Value |> Seq.find (fun e -> e.IdShort = "Properties") :?> Property
        props.Value <- "{}"
        let devices = project.Value |> Seq.find (fun e -> e.IdShort = "DeviceReferences")
        devices.IdShort <- deviceList
        let device = (devices :?> SubmodelElementList).Value.[0] :?> SubmodelElementCollection
        let works = device.Value |> Seq.find (fun e -> e.IdShort = "Works") :?> SubmodelElementList
        let motion = works.Value.[0] :?> SubmodelElementCollection
        let targetId = Guid.Parse((motion.Value |> Seq.find (fun e -> e.IdShort = "Guid") :?> Property).Value)
        if deviceList = "PassiveSystems" then
            project.IdShort <- (project.Value |> Seq.find (fun e -> e.IdShort = "Name") :?> Property).Value
        AasxFileIO.writeEnvironment env path None None
        let store = DsStore()
        match AasxImporter.importSequenceModelIntoStoreWithError store path with
        | Error message -> Assert.Fail message
        | Ok () ->
            let api = Assert.Single store.ApiDefs.Values
            Assert.Equal(ActionType.Latch, api.ActionType)
            Assert.Equal(Some targetId, api.TxGuid)
    finally
        if File.Exists path then File.Delete path

[<Theory>]
[<InlineData("uiwang-inline.aasx")>]
[<InlineData("uiwang-split.aasx")>]
let ``April exporter restores the old graph properties and bindings in either layout`` name =
    let s = DsStore()
    AasxImporter.importIntoStoreOrRaise s (uiwangFile name)
    let p = Assert.Single(s.Projects.Values)
    Assert.Equal("UiwangFixture", p.Author)
    Assert.Equal("1.2.3", p.Version)
    Assert.Equal<bool>((name = "uiwang-split.aasx"), p.LegacyExportProperties.Value.SplitDeviceAasx)
    Assert.Equal(DateTimeOffset.Parse("2026-04-03T09:54:43+09:00"), p.DateTime)
    Assert.Equal(2, s.Flows.Count)
    Assert.Equal(2, s.Works.Count)
    let line = s.Systems.[Assert.Single(p.ActiveSystemIds)]
    let valve = s.Systems.[Assert.Single(p.PassiveSystemIds)]
    Assert.Equal("Line", line.Name)
    Assert.Equal(Some "Conveyor", line.SystemType)
    Assert.Equal("Valve", valve.Name)
    let w = s.Works.[Guid.Parse "081493e3-a3f0-49c5-802c-0c597fd7bd75"]
    Assert.Equal(Some(TimeSpan.FromMilliseconds 325.), w.Duration)
    let sim = w.GetSimulationProperties().Value
    Assert.True(sim.IsFinished)
    Assert.Equal(Some "Clamp", sim.Motion)
    Assert.Equal(2, sim.NumRepeat)
    let call = Assert.Single(s.Calls.Values)
    let cp = call.GetSimulationProperties().Value
    Assert.Equal(CallType.SkipIfCompleted, cp.CallType)
    Assert.Equal(Some(TimeSpan.FromSeconds 7.), cp.Timeout)
    Assert.Equal(Some 25, cp.SensorDelay)
    let binding = Assert.Single(call.ApiCalls)
    let api = Assert.Single(s.ApiDefs.Values)
    Assert.Equal(valve.Id, api.ParentId)
    Assert.Equal(Some api.Id, binding.ApiDefId)
    let target = Guid.Parse "6d17e531-c87a-492f-b1ea-73dda5491e4e"
    Assert.Equal(Some target, api.TxGuid)
    Assert.Equal(Some target, api.RxGuid)
    Assert.Equal(Some "device command", api.Description)
    Assert.Equal("%IX0.0", binding.InTag.Value.Address)
    Assert.Equal("%QX0.0", binding.OutTag.Value.Address)
    Assert.Equal(ValueSpec.singleBool true, binding.InputSpec)
    Assert.Equal(ValueSpec.singleBool true, binding.OutputSpec)
    let guard = Assert.Single(call.Conditions)
    Assert.Equal(Some ConditionType.AutoAux, guard.Type)
    Assert.Equal(binding.Id, (Assert.Single guard.ApiCalls).Id)
    Assert.Equal(Some w.ParentId, binding.OriginFlowId)

[<Fact>]
let ``April metadata reference works and compound rising guards remain distinct`` () =
    let s = DsStore()
    AasxImporter.importIntoStoreOrRaise s (uiwangFile "uiwang-legacy-fields.aasx")
    let project = Assert.Single(s.Projects.Values)
    let props = project.LegacyExportProperties.Value
    Assert.Equal(Some "historical project description", props.Description)
    Assert.Equal(Some """{"types":["Conveyor"]}""", props.PresetSystemTypesStorage)
    Assert.Equal(Some "https://example.invalid/uiwang/", props.IriPrefix)
    Assert.Equal(Some "urn:synthetic:uiwang:fixture", props.GlobalAssetId)
    let line = s.Systems.[Assert.Single(project.ActiveSystemIds)]
    Assert.Equal(Some "urn:synthetic:shell:line", line.IRI)
    Assert.Equal(Some "urn:synthetic:uiwang:line", line.GetLoggingProperties().Value.IRI)
    let w = s.Works.Values |> Seq.find (fun it -> it.LocalName = "Close")
    let reference = s.Works.Values |> Seq.find (fun it -> it.LocalName = "CloseAgain")
    Assert.Equal(Some w.Id, reference.ReferenceOf)
    Assert.True(w.GetSimulationProperties().Value.ExternalStart)
    Assert.Equal(Some "sample script", w.GetSimulationProperties().Value.Script)
    let arrow = Assert.Single(s.ArrowWorks.Values)
    Assert.Equal(w.Id, arrow.SourceId)
    Assert.Equal(reference.Id, arrow.TargetId)
    Assert.Equal(ActionType.Latch, (Assert.Single s.ApiDefs.Values).ActionType)
    let guard = Assert.Single((Assert.Single s.Calls.Values).Conditions)
    Assert.True(guard.IsOR)
    Assert.True(guard.LegacyGroupRising)
    Assert.Equal(ContactKind.NoContact, (Assert.Single guard.ApiCalls).ContactKind)
    let leaf = Assert.Single guard.Children
    Assert.False(leaf.LegacyGroupRising)
    Assert.Equal(ContactKind.RisingPulse, (Assert.Single leaf.ApiCalls).ContactKind)
    let currentPath = tempAasx "retained-settings"
    try
        Assert.True(AasxExporter.exportFromStore s currentPath "" false false)
        let reloaded = DsStore()
        AasxImporter.importIntoStoreOrRaise reloaded currentPath
        let reloadedProps = (Assert.Single reloaded.Projects.Values).LegacyExportProperties.Value
        Assert.Equal(props.Description, reloadedProps.Description)
        Assert.Equal(props.PresetSystemTypesStorage, reloadedProps.PresetSystemTypesStorage)
        Assert.Equal(props.IriPrefix, reloadedProps.IriPrefix)
        Assert.Equal(props.GlobalAssetId, reloadedProps.GlobalAssetId)
        Assert.True((Assert.Single((Assert.Single reloaded.Calls.Values).Conditions)).LegacyGroupRising)
    finally
        if File.Exists currentPath then File.Delete currentPath

[<Theory>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``April split export requires the specific referenced device before replacing the loaded model`` (wrongDevice: bool) =
    let dir = Directory.CreateTempSubdirectory("uiwang-split-")
    let path = Path.Combine(dir.FullName, "uiwang-split.aasx")
    try
        File.Copy(uiwangFile "uiwang-split.aasx", path)
        if wrongDevice then
            let devices = dir.CreateSubdirectory("uiwang-split_devices")
            File.Copy(uiwangFile "uiwang-inline.aasx", Path.Combine(devices.FullName, "Valve.aasx"))
        let target = DsStore()
        let p = addProject target "Keep"
        match AasxImporter.importIntoStoreWithError target path with
        | Ok () -> Assert.Fail "an incomplete or mismatched device reference was accepted"
        | Error message ->
            Assert.Contains("Valve.aasx", message)
            Assert.Same(p, Assert.Single(target.Projects.Values))
    finally
        dir.Delete(true)

/// 2026-01 이전 저장본은 요소 idShort 에 고유 번호 접미사가 붙었다(Name1690). 지금 저장본의 프로젝트 SMC 에서
/// 정확한 "Name" Property 를 그렇게 바꿔 구포맷을 재현한다. 바꾼 개수를 돌려줘 시험 자체가 성립했는지 확인한다.
let private suffixProjectNameIdShort (env: AasCore.Aas3_1.Environment) : int =
    let sequenceModel = env.Submodels |> Seq.find (fun sm -> sm.IdShort = SubmodelModelIdShort)
    let projectSmc =
        sequenceModel.SubmodelElements
        |> Seq.pick (function :? SubmodelElementCollection as smc -> Some smc | _ -> None)
    let mutable renamed = 0
    for element in projectSmc.Value do
        match element with
        | :? Property as p when p.IdShort = "Name" ->
            p.IdShort <- "Name1690"
            renamed <- renamed + 1
        | _ -> ()
    renamed

/// 구포맷 파일은 지금 임포터가 값을 하나도 못 읽어 "이름 없는 빈 프로젝트" 로 조용히 열렸다 — 현장에서
/// "AASX 로딩이 안 된다" 로 보고된 증상. 거절 메시지를 돌려주고 대상 store 는 손대지 않아야 한다.
[<Fact>]
let ``an AASX with suffixed element idShorts is rejected instead of opening as an empty project`` () =
    let store = DsStore()
    let projectId = (addProject store "LegacyLine").Id
    let systemId = (addSystem store "Press" projectId true).Id
    (addFlow store "Main" systemId).Id |> ignore

    let modernPath = tempAasx "modern"
    let legacyPath = tempAasx "legacy"
    try
        Assert.True(AasxExporter.exportFromStore store modernPath "" false false)
        let env = AasxFileIO.readEnvironmentOrRaise modernPath
        Assert.True(suffixProjectNameIdShort env > 0, "프로젝트 SMC 에 Name Property 가 있어야 구포맷을 재현할 수 있다")
        AasxFileIO.writeEnvironment env legacyPath None None

        // 대조군 — 같은 모델의 현행 저장본은 이름까지 그대로 열린다.
        let fromModern = DsStore.empty()
        match AasxImporter.importIntoStoreWithError fromModern modernPath with
        | Ok () -> ()
        | Error error -> Assert.Fail error
        Assert.Equal("LegacyLine", (fromModern.Projects.Values |> Seq.head).Name)

        let target = DsStore.empty()
        match AasxImporter.importIntoStoreWithError target legacyPath with
        | Ok () -> Assert.Fail "구포맷 AASX 가 거절되지 않고 열렸다"
        | Error message -> Assert.Contains("구 포맷", message)
        Assert.Empty target.Projects
    finally
        for path in [ modernPath; legacyPath ] do
            if File.Exists path then File.Delete path

[<Theory>]
[<InlineData(SubmodelModelIdShort)>]
[<InlineData(LegacySubmodelIdShort)>]
let ``a declared sequence model with no project is rejected without replacing the current store`` (modelIdShort: string) =
    let source = DsStore.empty()
    let project = addProject source "EmptyLine"
    let path = tempAasx "missing-project"
    try
        Assert.True(AasxExporter.exportFromStore source path "" false false)
        let target = DsStore.empty()
        match AasxImporter.importIntoStoreWithError target path with
        | Error message -> Assert.Fail message
        | Ok () -> ()
        let original = target.Projects.[project.Id]
        Assert.Empty target.Works

        let env = AasxFileIO.readEnvironmentOrRaise path
        let model = env.Submodels |> Seq.find (fun sm -> sm.IdShort = SubmodelModelIdShort)
        model.IdShort <- modelIdShort
        model.SubmodelElements.Clear()
        AasxFileIO.writeEnvironment env path None None

        match AasxImporter.importIntoStoreWithError target path with
        | Ok () -> Assert.Fail "프로젝트가 없는 시퀀스 모델이 성공으로 반환됐다"
        | Error message -> Assert.Contains(modelIdShort, message)
        Assert.Single(target.Projects) |> ignore
        Assert.Same(original, target.Projects.[project.Id])
        Assert.Empty target.Flows
    finally
        if File.Exists path then File.Delete path
