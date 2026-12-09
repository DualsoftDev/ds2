module Ds2.Aasx.Tests.LegacyDeviceSourceTests

open System
open System.IO
open AasCore.Aas3_1
open Ds2.Aasx
open Ds2.Core.Store
open Xunit

let private fixture name = AasxFileIO.readEnvironmentOrRaise(Path.Combine(__SOURCE_DIRECTORY__, "Fixtures", "bUiwang", name))
let private project (env: AasCore.Aas3_1.Environment) =
    (env.Submodels |> Seq.find (fun model -> model.IdShort = "SequenceControlSubmodel")).SubmodelElements.[0] :?> SubmodelElementCollection
let private prop key (node: SubmodelElementCollection) =
    node.Value |> Seq.find (fun e -> e.IdShort = key) :?> Property
let private first key (node: SubmodelElementCollection) =
    (node.Value |> Seq.find (fun e -> e.IdShort = key) :?> SubmodelElementList).Value.[0] :?> SubmodelElementCollection

[<Theory>]
[<InlineData("matching")>]
[<InlineData("noOldIri")>]
[<InlineData("wrongIri")>]
[<InlineData("apiMismatch")>]
[<InlineData("conflict")>]
let ``resolve only the selected original device graph and retain the referencing project`` scenario =
    let temp = Directory.CreateTempSubdirectory()
    let save name env =
        let path = Path.Combine(temp.FullName, name)
        AasxFileIO.writeEnvironment env path None None
        path
    try
        let target = fixture "uiwang-split.aasx"
        let targetProject = project target
        (prop "Name" targetProject).Value <- "Referenced project"
        let reference = first "DeviceReferences" targetProject
        reference.Value.Remove(prop "DeviceRelativePath" reference) |> ignore
        (prop "DeviceIRI" reference).Value <- "urn:legacy:valve"
        let targetPath = save "target.aasx" target

        let source = fixture "uiwang-inline.aasx"
        let system = first "DeviceReferences" (project source)
        let iri = prop "IRI" system
        if scenario = "noOldIri" then system.Value.Remove(iri) |> ignore
        else iri.Value <- if scenario = "wrongIri" then "urn:other" else "urn:legacy:valve"
        if scenario = "apiMismatch" then (prop "Name" (first "ApiDefs" system)).Value <- "Other"
        let sourcePath = save "source.aasx" source
        let sources =
            if scenario = "conflict" then
                (prop "Name" (first "Works" system)).Value <- "DifferentWork"
                [ sourcePath; save "conflictingCopy.aasx" source ]
            else [ sourcePath ]
        let store = DsStore()
        match AasxImporter.importSequenceWithDeviceSourcesIntoStoreWithError store targetPath sources with
        | Ok () ->
            Assert.Contains(scenario, [| "matching"; "noOldIri" |])
            let imported = Assert.Single store.Projects.Values
            Assert.Equal("Referenced project", imported.Name)
            Assert.Equal(Some "urn:legacy:valve", store.Systems.[Assert.Single imported.PassiveSystemIds].IRI)
            Assert.Single(store.ApiDefs.Values) |> ignore
        | Error reason ->
            Assert.Contains(scenario, [| "wrongIri"; "apiMismatch"; "conflict" |])
            Assert.False(String.IsNullOrWhiteSpace reason)
            Assert.Empty store.Projects
    finally
        temp.Delete(true)

[<Fact>]
let ``early camel metadata plus Work period and default API period restore without split flag`` () =
    let temp = Directory.CreateTempSubdirectory()
    try
        let source = fixture "uiwang-inline.aasx"
        let root = project source
        (prop "Properties" root).Value <- """{"iriPrefix":"urn:early:"}"""
        let device = first "DeviceReferences" root
        (prop "Properties" (first "Works" device)).Value <- """{"period":"00:00:01.250","externalStart":false}"""
        let apiProps = prop "Properties" (first "ApiDefs" device)
        apiProps.Value <- apiProps.Value.Insert(apiProps.Value.IndexOf('{') + 1, "\"period\":0,")
        let path = Path.Combine(temp.FullName, "early.aasx")
        AasxFileIO.writeEnvironment source path None None
        let store = DsStore()
        match AasxImporter.importSequenceModelIntoStoreWithError store path with
        | Error reason -> Assert.Fail reason
        | Ok () ->
            Assert.Equal(Some "urn:early:", (Assert.Single store.Projects.Values).LegacyExportProperties.Value.IriPrefix)
            let api = Assert.Single store.ApiDefs.Values
            Assert.Equal(Some(TimeSpan.FromMilliseconds 1250.), store.Works.[api.TxGuid.Value].Duration)
    finally
        temp.Delete(true)
