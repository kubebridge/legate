// SPDX-License-Identifier: Apache-2.0
open System
open System.IO
open System.Net
open System.Text.RegularExpressions

let args = fsi.CommandLineArgs |> Array.skip 1
let html = File.ReadAllText(args[0])
let read attribute =
    Regex.Matches(html, $"<code {attribute}=\"([^\"]+)\">(.*?)</code>", RegexOptions.Singleline)
    |> Seq.map (fun m -> m.Groups[1].Value, WebUtility.HtmlDecode(Regex.Replace(m.Groups[2].Value, "<[^>]+>", "")))
    |> Map.ofSeq
let snippets, fsharp = read "data-snippet", read "data-snippet-fs"
// F# keeps the functions that main uses in fragments of their own.
let functions = set ["agent"; "ask"]
if Set.ofSeq snippets.Keys + functions <> Set.ofSeq fsharp.Keys then failwith "Every Build-page fragment needs both a C# and an F# version."
let code name = snippets |> Map.find name
let guide = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[0])), "..", "Docs", "getting-started-hosted.md"))
let fence before language = Regex.Match(guide, $"{before}```{language}[^\\n]*\\n(.*?)```", RegexOptions.Singleline).Groups[1].Value
let normalized text = Regex.Replace(text, "\\s+", " ").Trim()
let progression = ["imports"; "register"; "pipeline"; "handler"; "run"] |> List.map code |> String.concat "\n"
if normalized (fence "" "csharp") <> normalized progression then failwith "Hosted-guide progression differs from compiled Build-page fragments."
let fsharpCode = List.map (fun name -> fsharp[name])
let fsharpProgression = fsharpCode ["imports"; "agent"; "ask"] @ "[<EntryPoint>] let main args =" :: fsharpCode ["register"; "pipeline"; "handler"; "run"] |> String.concat "\n"
if normalized (fence "" "fsharp") <> normalized fsharpProgression then failwith "Hosted-guide F# progression differs from the Build-page fragments."
// Its using line cannot stay inside the class below, so the output opens the namespace instead.
let deployment = Regex.Replace(fence "<!-- compile:deployment -->\\s*" "csharp", "(?m)^using .*;\\s*", "")
if String.IsNullOrWhiteSpace deployment then failwith "Missing documented distributed composition fixture."
let output =
    "// SPDX-License-Identifier: Apache-2.0\n// Generated from the delivered Build page, never a maintained approximation.\n"
    + code "imports"
    + "\nusing Microsoft.AspNetCore.Builder;\nusing Microsoft.AspNetCore.Http;\nusing Microsoft.Extensions.DependencyInjection;\nusing Legate.Storage;\n"
    + "namespace Legate.AspNetCore.Tests;\ninternal static class BuildPageFixture {\n"
    + "internal static WebApplication Build(string[] args, Action<WebApplicationBuilder> configure) {\n"
    + code "register" + "\nconfigure(builder);\n" + code "pipeline" + "\n" + code "handler" + "\nreturn app;\n}\n"
    + "internal static async Task Read(SessionClient client, Session session, CancellationToken cancellationToken) {\n" + code "events" + "\n}\n"
    + "internal static async Task<TurnResult> Wait(SessionClient client, Session session) {\n" + code "wait" + "\nreturn result;\n}\n"
    + "internal static async Task Controls(SessionClient client, Session session, HttpContext context) {\n" + code "controls" + "\n}\n"
    + "internal static async Task Run(WebApplication app) {\n" + code "run" + "\n}\n" + deployment + "\n}\n"
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args[1]))) |> ignore
File.WriteAllText(args[1], output, Text.UTF8Encoding(false))
printfn "Extracted %d Build-page C# fragments into %s" snippets.Count args[1]
