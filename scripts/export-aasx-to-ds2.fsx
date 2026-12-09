// 저장소 루트에서 한 번 빌드한 뒤 실행한다.
//   dotnet build Solutions/Convert/Ds2.Aasx/Ds2.Aasx.fsproj
//   dotnet build Solutions/Convert/Ds2.Text/Ds2.Text.fsproj
//   dotnet fsi scripts/export-aasx-to-ds2.fsx "입력.aasx" "출력.ds2"
// 분할 저장된 AASX는 장치 파일을 원래 상대 경로에 둔다.

#r "nuget: AasCore.Aas3_1, 1.0.0"
#r "../Solutions/Core/Ds2.Core/bin/Debug/net9.0/Ds2.Core.dll"
#r "../Solutions/Convert/Ds2.Aasx/bin/Debug/net9.0/Ds2.Aasx.dll"
#r "../Solutions/Convert/Ds2.Text/bin/Debug/net9.0/Ds2.Text.dll"

open System
open System.IO
open System.Text
open Ds2.Aasx
open Ds2.Core
open Ds2.Core.Store
open Ds2.Text

let export (input: string) (output: string) deviceSources =
    if not (String.Equals(Path.GetExtension(input), ".aasx", StringComparison.OrdinalIgnoreCase)) ||
       not (String.Equals(Path.GetExtension(output), ".ds2", StringComparison.OrdinalIgnoreCase)) then
        invalidArg "path" "입력은 .aasx, 출력은 .ds2 파일이어야 합니다."

    let store = DsStore()
    match AasxImporter.importSequenceWithDeviceSourcesIntoStoreWithError store input deviceSources with
    | Ok () -> ()
    | Error reason -> raise (InvalidDataException(reason))
    let project = Seq.exactlyOne store.Projects.Values
    let text = Ds2TextWriter.writeModel store project.Id
    let target = Path.GetFullPath(output)
    Directory.CreateDirectory(Path.GetDirectoryName(target)) |> ignore
    AtomicFile.write target (fun stream ->
        use writer = new StreamWriter(stream, UTF8Encoding(false, true), 4096, leaveOpen = true)
        writer.Write(text))
    printfn "%s (Flow %d, Work %d, Call %d)" target store.Flows.Count store.Works.Count store.Calls.Count

// dotnet fsi appends this switch after the script arguments when DOTNET_CLI_UI_LANGUAGE is set.
let arguments =
    fsi.CommandLineArgs
    |> Array.skip 1
    |> Array.filter (fun arg -> not (arg.StartsWith("--preferreduilang:", StringComparison.Ordinal)))

match arguments with
| args when args.Length >= 2 && (args.Length - 2) % 2 = 0 && (args.[2..] |> Array.chunkBySize 2 |> Array.forall (fun pair -> pair.[0] = "--device-source")) ->
    let sources = args.[2..] |> Array.chunkBySize 2 |> Array.map (fun pair -> pair.[1]) |> Array.toList
    try export args.[0] args.[1] sources
    with ex ->
        eprintfn "%s" ex.Message
        exit 1
| _ ->
    eprintfn "사용법: dotnet fsi scripts/export-aasx-to-ds2.fsx <입력.aasx> <출력.ds2> [--device-source 장치원본.aasx]..."
    exit 2
