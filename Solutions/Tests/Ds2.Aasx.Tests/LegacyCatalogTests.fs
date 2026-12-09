module Ds2.Aasx.Tests.LegacyCatalogTests

open System
open System.IO
open System.Text.Json
open AasCore.Aas3_1
open Ds2.Aasx
open Ds2.Core
open Ds2.Core.Store
open Xunit

let private catalogId = "62259462-30c0-4fb7-980d-102413d9686d"
let private apiId = "9995796a-6848-4c9b-b696-3cced25909d7"
let private binding value =
    sprintf """{"Guid":"%s","InputSpec":{"$type":"Double","Value":{"Case":"Single","Fields":[%s]}},"OutputSpec":{"$type":"Boolean","Value":{"Case":"Single","Fields":[true]}}}""" catalogId value

// Use the shipped synthetic sequence graph as an envelope for this older layout.
let private withCatalogGuards refs guards action =
    let old = Path.Combine(__SOURCE_DIRECTORY__, "Fixtures", "bUiwang", "uiwang-inline.aasx")
    let env = AasxFileIO.readEnvironmentOrRaise old
    let sm = env.Submodels |> Seq.find (fun m -> m.IdShort = AasxSemantics.LegacySubmodelIdShort)
    env.Submodels <- ResizeArray [sm]
    let rec configure (element: ISubmodelElement) =
        match element with
        | :? SubmodelElementList as list -> list.Value |> Seq.iter configure
        | :? SubmodelElementCollection as row ->
            let get key = row.Value |> Seq.tryFind (fun p -> p.IdShort = key)
            let put key value =
                match get key with
                | Some (:? Property as p) -> p.Value <- value
                | _ -> row.Value.Add(Property(DataTypeDefXsd.String, idShort = key, value = value))
            match row.IdShort with
            | "Project" ->
                put "Properties" """{"Author":"Example","Version":"1","DateTime":"2026-01-09T13:45:05","Nameplate":{},"HandoverDocumentation":{}}"""
            | "System" | "Work" | "Flow" -> put "Properties" "{}"
            | "ApiDef" -> put "Properties" """{"IsPush":false}"""
            | "ApiCall" ->
                put "Guid" catalogId
                put "Properties" (sprintf """{"ApiDef":"%s"}""" apiId)
                put "IOTags" """{"InTag":{"Tag":{"$type":"Double","Name":"Measured","Address":"D21","Value":{"$tv":{"$type":"Double","v":2.75}}}},"OutTag":{"Tag":{"$type":"Boolean","Name":"Command","Address":"Q0.3","Value":{"$tv":{"$type":"Boolean","v":false}}}}}"""
            | "Call" ->
                for key in ["ApiCalls"; "CallConditions"] do
                    get key |> Option.iter (fun p -> row.Value.Remove(p) |> ignore)
                put "Properties" (sprintf """{"ApiCalls":[%s]}""" refs)
                for key, value in guards do put key value
            | _ -> ()
            row.Value |> Seq.iter configure
        | _ -> ()
    sm.SubmodelElements |> Seq.iter configure
    let path = Path.Combine(Path.GetTempPath(), $"pascal-catalog-{Guid.NewGuid():N}.aasx")
    try
        AasxFileIO.writeEnvironment env path None None
        action path
    finally File.Delete path

let private withCatalog refs action = withCatalogGuards refs [] action

[<Fact>]
let ``a Pascal registry preserves signal identity address width default and per-use values`` () =
    withCatalog (binding "28.765") (fun path ->
        let store = DsStore()
        match AasxImporter.importSequenceModelIntoStoreWithError store path with
        | Error message -> Assert.Fail message
        | Ok () -> ()
        let ac = Assert.Single((Assert.Single store.Calls.Values).ApiCalls)
        Assert.Equal(Guid.Parse catalogId, ac.Id)
        Assert.Equal(Some (Guid.Parse apiId), ac.ApiDefId)
        Assert.Equal(Float64Value(Single 28.765), ac.InputSpec)
        Assert.Equal(BoolValue(Single true), ac.OutputSpec)
        let i, o = ac.InTag.Value, ac.OutTag.Value
        Assert.Equal(("Measured", "D21", IOTagDataType.LREAL), (i.Name, i.Address, i.DataType))
        Assert.Equal(("Command", "Q0.3", IOTagDataType.BOOL), (o.Name, o.Address, o.DataType))
        Assert.Equal(2.75, JsonSerializer.SerializeToElement(i.DefaultValue.Value).GetDouble())
        Assert.False(JsonSerializer.SerializeToElement(o.DefaultValue.Value).GetBoolean()))

[<Fact>]
let MissingCatalogReferenceFails () =
    let missing = "e49dcb4f-3d30-4a4e-8585-8fb458da9b6d"
    withCatalog (sprintf """{"Guid":"%s"}""" missing) (fun path ->
        let store = DsStore()
        match AasxImporter.importSequenceModelIntoStoreWithError store path with
        | Ok () -> Assert.Fail "Missing catalog reference accepted."
        | Error e -> Assert.Contains(missing, e)
        Assert.Empty store.Projects)

[<Fact>]
let DetachedCatalogEntryPreservesDeviceBindingWithoutAnInventedCall () =
    withCatalog "" (fun path ->
        let store = DsStore()
        AasxImporter.importIntoStoreOrRaise store path
        Assert.Empty((Assert.Single store.Calls.Values).ApiCalls)
        let catalog = store.Systems.Values |> Seq.choose (fun s -> s.LegacyProperties |> Option.bind _.UnusedApiCalls) |> Seq.exactlyOne
        let entry = Assert.Single(catalog)
        Assert.Equal(Guid.Parse catalogId, entry.Id)
        Assert.Equal("D21", entry.InTag.Value.Address)
        Assert.Equal(Some (Guid.Parse apiId), entry.ApiDefId))

[<Fact>]
let HistoricalGuardsAndEachDirectUseKeepTheirOwnValues () =
    let guards = [ "ActiveTriggers", sprintf """{"Conditions":[%s]}""" (binding "3"); "AutoConditions", """{"Conditions":[]}""" ]
    withCatalogGuards (binding "1" + "," + binding "2") guards (fun path ->
        let load () =
            let s = DsStore()
            AasxImporter.importIntoStoreOrRaise s path
            Assert.Single(s.Calls.Values)
        let c = load ()
        Assert.Equal(Float64Value(Single 1.), c.ApiCalls.[0].InputSpec)
        Assert.Equal(Float64Value(Single 2.), c.ApiCalls.[1].InputSpec)
        Assert.Equal(Guid.Parse catalogId, c.ApiCalls.[0].Id)
        Assert.NotEqual(c.ApiCalls.[0].Id, c.ApiCalls.[1].Id)
        Assert.Equal(Some (Guid.Parse catalogId), c.ApiCalls.[1].LegacyCatalogId)
        Assert.Equal(c.ApiCalls.[1].Id, (load ()).ApiCalls.[1].Id)
        let skip = c.Conditions |> Seq.find (fun g -> g.Type = Some ConditionType.SkipAction)
        Assert.True(skip.IsInverted)
        Assert.Equal(Float64Value(Single 3.), (Assert.Single skip.ApiCalls).InputSpec)
        Assert.Equal(Guid.Parse catalogId, (Assert.Single skip.ApiCalls).Id)
        let auto = c.Conditions |> Seq.find (fun g -> g.Type = Some ConditionType.AutoAux)
        Assert.Empty(auto.ApiCalls)
        Assert.True(auto.LegacyEvaluateEmpty))
