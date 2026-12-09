module Ds2.Aasx.Tests.Ds2TextExportTests

open System
open System.IO
open Xunit
open Ds2.Core
open Ds2.Core.Store
open Ds2.Aasx
open Ds2.Text
open Ds2.TestKit.ModelBuilder

let private loadFixture () =
    let store = DsStore()
    let project, _, _, work = setupBasicHierarchy store
    let device = addSystem store "Clamp head" project.Id false
    let ready = addApiDef store "Travel.Ready" device.Id
    let start = addApiDef store "Start" device.Id
    let guardId = addCallWithLinkedApiDefs store work.Id device.Name ready.Name [ ready.Id ]
    let startId = addCallWithLinkedApiDefs store work.Id device.Name start.Name [ start.Id ]
    let input = store.Calls.[guardId].ApiCalls.[0]
    input.InTag <- Some (IOTag("MeasuredTravel", "D10", ""))
    input.InputSpec <- ValueSpec.singleInt16 4s
    let condition = Condition(Type = Some ConditionType.AutoAux)
    condition.ApiCalls.Add(input)
    store.Calls.[startId].Conditions.Add(condition)
    let arrow = ArrowBetweenCalls(work.Id, guardId, startId, ArrowType.Start)
    store.DirectWrite(store.ArrowCalls, arrow)

    let path = Path.Combine(Path.GetTempPath(), $"ds2-text-{Guid.NewGuid():N}.aasx")
    try
        Assert.True(AasxExporter.exportFromStore store path "" false false)
        let restored = DsStore()
        AasxImporter.importIntoStoreOrRaise restored path
        restored, project.Id, guardId, startId, start.Id
    finally
        File.Delete(path)

[<Theory>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``v1 AASX exports a dotted API name consistently in calls relations and shared input conditions`` writeIdentity =
    let restored, projectId, guardId, _, _ = loadFixture ()
    let source =
        if writeIdentity then Ds2TextWriter.writeWithOptions restored projectId { WriteIdentity = true }
        else Ds2TextWriter.write restored projectId
    let guard = "\"Clamp head\".\"Travel.Ready\""
    let suffix = if writeIdentity then $" #\"{guardId:D}\"" else ""
    Assert.Contains(guard + suffix + " {", source)
    Assert.Contains(guard + " > \"Clamp head\".Start;", source)
    Assert.Contains("input int16 at \"D10\" == 4;", source)
    Assert.Contains($"start when {guard} from TestSystem.TestFlow.TestWork.{guard} as int16 == 4;", source)

[<Fact>]
let ``different API identity still rejects an otherwise valid dotted condition name`` () =
    let restored, projectId, _, startId, differentApiId = loadFixture ()
    let leaf = restored.Calls.[startId].Conditions.[0].ApiCalls.[0]
    leaf.ApiDefId <- Some differentApiId
    let error =
        Assert.Throws<NotSupportedException>(fun () -> Ds2TextWriter.write restored projectId |> ignore)
    Assert.Contains("DS2TEXT_CONDITION_TARGET", error.Message)
    Assert.Contains(string leaf.Id, error.Message)

[<Fact>]
let ``an unspecified input keeps the physical address and PLC type`` () =
    let restored, projectId, guardId, _, _ = loadFixture ()
    let binding = restored.Calls.[guardId].ApiCalls.[0]
    binding.InputSpec <- UndefinedValue
    binding.InTag.Value.DataType <- IOTagDataType.INT
    let source = Ds2TextWriter.write restored projectId
    Assert.Contains("input undefined at \"D10\" as int16;", source)
    Assert.Contains("output undefined;", source)

[<Fact>]
let ``full model text preserves distinct Call occurrences and exact unsigned values`` () =
    let store, projectId, guardId, _, _ = loadFixture ()
    let original = store.Calls.[guardId]
    let reference = addReferenceCall store original.Id original.ParentId
    original.ApiCalls.[0].OutputSpec <- UInt64Value (Single UInt64.MaxValue)

    let source = Ds2TextWriter.writeModel store projectId
    let callRecord id =
        let prefix = $"    @call #\"{id:D}\" "
        let line = source.Split('\n') |> Array.find (fun s -> s.StartsWith(prefix, StringComparison.Ordinal))
        System.Text.Json.Nodes.JsonNode.Parse(line.Substring(prefix.Length).TrimEnd(';'))
    Assert.Equal(string guardId, (callRecord reference).["referenceOf"].GetValue<string>())
    let bindings = (callRecord guardId).["apiCalls"].AsArray()
    Assert.Single(bindings) |> ignore
    Assert.Equal(string original.ApiCalls.[0].Id, bindings.[0].["id"].GetValue<string>())
    Assert.Contains("18446744073709551615", source)

[<Fact>]
let ``a standalone device project may use its System GUID while other duplicate IDs are rejected`` () =
    let store = DsStore()
    let project = addProject store "Device"
    let system = addSystem store "Device" project.Id true
    store.Systems.Remove(system.Id) |> ignore
    system.Id <- project.Id
    store.DirectWrite(store.Systems, system)
    project.ActiveSystemIds.[0] <- system.Id

    let source = Ds2TextWriter.writeModel store project.Id
    Assert.Contains($"@project #\"{project.Id:D}\"", source)
    Assert.Contains($"@system #\"{system.Id:D}\"", source)

    let flow = addFlow store "Flow" system.Id
    store.Flows.Remove(flow.Id) |> ignore
    flow.Id <- system.Id
    store.DirectWrite(store.Flows, flow)
    Assert.Throws<InvalidDataException>(fun () -> Ds2TextWriter.writeModel store project.Id |> ignore) |> ignore

[<Fact>]
let ``native output rejects a missing ApiDef target before serializing the Call`` () =
    let store, projectId, guardId, _, _ = loadFixture ()
    let missing = Guid.NewGuid()
    store.Calls.[guardId].ApiCalls.[0].ApiDefId <- Some missing
    let error = Assert.Throws<InvalidDataException>(fun () -> Ds2TextWriter.writeModel store projectId |> ignore)
    Assert.Contains(string missing, error.Message)
