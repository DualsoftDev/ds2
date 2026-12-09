module Ds2.Aasx.Tests.TransitionalFlatTests

open System
open System.IO
open AasCore.Aas3_1
open Xunit
open Ds2.Aasx
open Ds2.Core
open Ds2.Core.Store
open Ds2.TestKit.ModelBuilder

let private firstItem name (node: SubmodelElementCollection) =
    let list = node.Value |> Seq.find (fun e -> e.IdShort = name) :?> SubmodelElementList
    list.Value.[0] :?> SubmodelElementCollection

let private setProperty name value (node: SubmodelElementCollection) =
    match node.Value |> Seq.tryFind (fun e -> e.IdShort = name) with
    | Some (:? Property as p) -> p.Value <- value
    | Some _ -> failwith $"Expected an AAS property at {name}"
    | None -> node.Value.Add(Property(DataTypeDefXsd.String, idShort = name, value = value))

let private pulse = """{"Case":"Real","Fields":[{"Case":"OneShot"},{"Case":"Append","Fields":[200]}]}"""
let private guard = """[{"id":"ade056d5-2995-4dc1-8b94-ef2d5ca0bb82","type":2,"conditions":[{"id":"08c9e02b-e041-40e4-b4ab-5b85077030c9","name":"valve","inTag":{"address":"P02","dataType":{"Case":"Bool"}}}],"children":[],"isOR":false,"isInverted":true}]"""

let private importPackage invalidSensing =
    let path = Path.Combine(Path.GetTempPath(), $"ds2-old-policy-{Guid.NewGuid():N}.aasx")
    try
        let original = DsStore()
        let _, system, _, work = setupBasicHierarchy original
        let api = addApiDef original "Run" system.Id
        let callId = addCallWithLinkedApiDefs original work.Id system.Name api.Name [api.Id]
        Assert.True(AasxExporter.exportFromStore original path "" false false)
        let env = AasxFileIO.readEnvironmentOrRaise path
        let model = env.Submodels |> Seq.find (fun sm -> sm.IdShort = AasxSemantics.SubmodelModelIdShort)
        let project = model.SubmodelElements.[0] :?> SubmodelElementCollection
        let line = firstItem "ActiveSystems" project
        let apiRow = firstItem "ApiDefs" line
        let call = line |> firstItem "Works" |> firstItem "Calls"
        let current = call.Value |> Seq.tryFind (fun e -> e.IdShort = "Conditions")
        current |> Option.iter (fun e -> call.Value.Remove(e) |> ignore)
        setProperty "CallConditions" guard call
        setProperty "InTag" """{"name":"limit","address":"P01","dataType":{"Case":"Bool"}}""" (firstItem "ApiCalls" call)
        setProperty "ActionType" pulse apiRow
        if invalidSensing then setProperty "SensingType" pulse apiRow
        AasxFileIO.writeEnvironment env path None None
        let loaded = DsStore()
        let result = AasxImporter.importSequenceModelIntoStoreWithError loaded path
        result, loaded, api.Id, callId
    finally
        File.Delete(path)

[<Fact>]
let ``transitional PLC BOOL pulse time and nested inverted guard survive import`` () =
    let result, loaded, apiId, callId = importPackage false
    match result with
    | Error reason -> Assert.Fail(reason)
    | Ok () ->
        Assert.Equal(ActionType.Pulse(Some 200), loaded.ApiDefs.[apiId].ActionType)
        let call = loaded.Calls.[callId]
        let binding = Assert.Single(call.ApiCalls)
        Assert.Equal("P01", binding.InTag.Value.Address)
        Assert.Equal(IOTagDataType.BOOL, binding.InTag.Value.DataType)
        let group = Assert.Single(call.Conditions)
        Assert.Equal(Guid.Parse "ade056d5-2995-4dc1-8b94-ef2d5ca0bb82", group.Id)
        Assert.True(group.IsInverted)
        Assert.Equal(Some ConditionType.SkipAction, group.Type)
        let leaf = Assert.Single(group.ApiCalls)
        Assert.Equal(Guid.Parse "08c9e02b-e041-40e4-b4ab-5b85077030c9", leaf.Id)
        Assert.Equal("P02", leaf.InTag.Value.Address)
        Assert.Equal(IOTagDataType.BOOL, leaf.InTag.Value.DataType)

[<Fact>]
let ``unsupported transitional sensing policy reports its source case`` () =
    match importPackage true with
    | Error reason, loaded, _, _ ->
        Assert.Contains("OneShot", reason)
        Assert.Empty(loaded.Projects)
    | Ok (), _, _, _ -> Assert.Fail("Unsupported sensing policy was imported.")
