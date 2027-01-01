// SPDX-License-Identifier: Apache-2.0
// Writes the C# and F# samples of the published guides and the showcase pages into projects under
// artifacts/samples that reference src/. Building them finds the samples that no longer match the API.
//
// A sample with a file title is a whole file and gets no help. Files beside a Program file become one
// application, the others a library. A sample without a title is a fragment: it is wrapped in a method and
// can use the names in .build/samples/Context and every namespace opened earlier on its page.
module Samples

open System
open System.IO
open System.Net
open System.Text.Json
open System.Text.RegularExpressions
open Markdig
open Markdig.Syntax

type private Sample =
    {
        /// Path from the repository root, such as Docs/tools.md.
        Page: string
        /// The project and file extension: cs or fs.
        Language: string
        /// The file name, or "" for a fragment.
        Title: string
        /// Each line with its number on the page.
        Lines: (int * string) array
    }

type private Part =
    | Opening
    | Declaration
    | Statement

let private numbered first (text: string) =
    text.ReplaceLineEndings("\n").TrimEnd().Split '\n'
    |> Array.mapi (fun index line -> first + index, line)

let private published (root: string) =
    use nav =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "Docs", "nav.json")))

    [
        for group in nav.RootElement.GetProperty("groups").EnumerateArray() do
            for page in group.GetProperty("pages").EnumerateArray() do
                if page.ValueKind = JsonValueKind.String then
                    page.GetString()
                else
                    page.GetProperty("file").GetString()
    ]

let private guide (root: string) (file: string) =
    let document = Markdown.Parse(File.ReadAllText(Path.Combine(root, "Docs", file)))

    [
        for fence in document.Descendants<FencedCodeBlock>() do
            let language =
                match fence.Info with
                | "csharp" -> "cs"
                | "fsharp" -> "fs"
                | _ -> ""

            if language <> "" then
                {
                    Page = "Docs/" + file
                    Language = language
                    Title = Regex.Match(string fence.Arguments, "title=\"([^\"]+)\"").Groups[1].Value
                    Lines = numbered (fence.Line + 2) (fence.Lines.ToString())
                }
    ]

let private showcase (file: string) =
    let html = (File.ReadAllText file).ReplaceLineEndings "\n"

    let tabs =
        Regex.Matches(
            html,
            "data-tab=\"([CF])#\">(?<before>.*?)<pre(?<attributes>[^>]*)><code[^>]*>(?<code>.*?)</code></pre>",
            RegexOptions.Singleline
        )

    [
        for tab in tabs do
            if not (tab.Groups["attributes"].Value.Contains "shell") then
                let code = tab.Groups["code"]

                let first =
                    1 + (html.Substring(0, code.Index) |> Seq.filter ((=) '\n') |> Seq.length)

                {
                    Page = "site/" + Path.GetFileName file
                    Language = tab.Groups[1].Value.ToLowerInvariant() + "s"
                    Title = Regex.Match(tab.Groups["before"].Value, @"<figcaption>([\w.]+)").Groups[1].Value
                    Lines = numbered first (WebUtility.HtmlDecode(Regex.Replace(code.Value, "<[^>]+>", "")))
                }
    ]

/// An unindented line that starts with a word decides what it and the lines below it are.
let private split (sample: Sample) =
    let opening, declaration =
        match sample.Language with
        | "cs" -> @"^using (?!var )[\w.= ]+;$", @"^(?:public|internal|sealed|record|class)\b|^\[\w"
        | _ -> "^open ", @"^type |^\[<"

    let decide previous (_, line: string) =
        if Regex.IsMatch(line, opening) then
            Opening
        elif Regex.IsMatch(line, declaration) then
            Declaration
        elif previous = Opening || Regex.IsMatch(line, @"^\w") then
            Statement
        else
            previous

    let parts = sample.Lines |> Array.scan decide Statement |> Array.tail

    fun part ->
        Array.zip parts sample.Lines
        |> Array.filter (fun (found, (_, line)) -> found = part && line.Trim() <> "")
        |> Array.map snd

/// The lines with compiler errors pointing at the page they came from.
let private located (root: string) (sample: Sample) indent (lines: (int * string) array) =
    let page = Path.Combine(root, sample.Page).Replace('\\', '/')

    [
        for index, (number, line) in Array.indexed lines do
            if index = 0 || fst lines[index - 1] <> number - 1 then
                $"#line {number} \"{page}\""

            if line = "" then "" else String.replicate indent " " + line
    ]

let private fragment root (context: string list) (earlier: string list) (sample: Sample) =
    let part = split sample
    let name = Regex.Replace(sample.Page, @"\W", "_") + $"_{fst sample.Lines[0]}"
    let own = part Opening |> located root sample 0
    let declarations = part Declaration |> located root sample 0
    let statements = part Statement

    let body, unfinished =
        match Array.tryLast statements with
        // The exit code of a program whose main is not shown.
        | Some(number, "0") ->
            Array.append (Array.take (statements.Length - 1) statements) [| number, "return 0" |], false
        | _ -> statements, true

    let text =
        match sample.Language with
        | "cs" ->
            [
                // C# warns about a namespace that is opened twice.
                yield! context @ earlier |> List.except (part Opening |> Seq.map snd)
                yield! own
                $"namespace {name};"
                yield! declarations
                if body.Length > 0 then
                    "sealed class Fragment : Context {"
                    "static async Task Run() {"
                    yield! located root sample 0 body
                    "}}"
            ]
        | _ ->
            [
                $"module {name}"
                yield! context @ earlier
                yield! own
                yield! declarations
                if body.Length > 0 then
                    "let run () ="
                    "    task {"
                    yield! located root sample 8 body

                    if unfinished then
                        "        return ()"

                    "    }"
            ]

    $"{name}.{sample.Language}", text

let private properties =
    """<Project>
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$(MSBuildThisFileDirectory)../../src/*/*.fsproj" Exclude="$(MSBuildThisFileDirectory)../../src/Legate.Testing/*" />
    <PackageReference Include="Microsoft.AspNetCore.Authentication.JwtBearer" />
    <PackageReference Include="Microsoft.Extensions.AI" />
    <PackageReference Include="OpenTelemetry.Exporter.OpenTelemetryProtocol" />
    <PackageReference Include="OpenTelemetry.Extensions.Hosting" />
    <PackageReference Include="xunit" />
  </ItemGroup>
  <ItemGroup Condition="'$(MSBuildProjectExtension)' == '.fsproj'">
    <PackageReference Include="FSharp.Core" />
    <PackageReference Include="FSharp.Control.TaskSeq" />
  </ItemGroup>
</Project>
"""

/// Writes the projects and returns the solution that holds them.
let write (root: string) =
    let output = Path.Combine(root, "artifacts", "samples")

    // An unchanged file keeps its time, so that only changed samples compile again.
    let save (path: string) (text: string) =
        let file = Path.Combine(output, path)
        Directory.CreateDirectory(Path.GetDirectoryName file) |> ignore

        if not (File.Exists file) || File.ReadAllText file <> text then
            File.WriteAllText(file, text)

    let lines (text: string list) = String.Join("\n", text) + "\n"

    let samples =
        [
            yield! published root |> List.collect (guide root)
            yield!
                Directory.GetFiles(Path.Combine(root, "site"), "*.html")
                |> Array.sort
                |> Seq.collect showcase
        ]

    for page, found in samples |> List.groupBy (fun sample -> sample.Page) do
        let count language =
            found |> List.filter (fun sample -> sample.Language = language) |> List.length

        if count "cs" <> count "fs" then
            failwith $"""{page} has {count "cs"} C# samples and {count "fs"} F# samples."""

    let project (name: string) sdk (settings: string) (files: string list) =
        let path = $"{name}/{name}.{name.Substring(name.Length - 2)}proj"

        save
            path
            (lines
                [
                    $"<Project Sdk=\"{sdk}\">"
                    $"  {settings}"
                    "  <ItemGroup>"
                    for file in files do
                        $"    <Compile Include=\"{file}\" />"
                    "  </ItemGroup>"
                    "</Project>"
                ])

        path

    let projects =
        [
            for language in [ "cs"; "fs" ] do
                let files, fragments =
                    samples
                    |> List.filter (fun sample -> sample.Language = language)
                    |> List.partition (fun sample -> sample.Title <> "")

                let programs, library =
                    files
                    |> List.groupBy (fun file -> file.Page)
                    |> List.partition (fun (_, files) ->
                        files |> List.exists (fun file -> file.Title = "Program." + language))

                let saveFiles name (files: Sample list) =
                    [
                        for file in files do
                            save $"{name}/{file.Title}" (lines (located root file 0 file.Lines))
                            file.Title
                    ]

                for page, files in programs do
                    let name = $"{Path.GetFileName(page).Replace('.', '-')}-{language}"

                    let web =
                        files
                        |> List.exists (fun file ->
                            file.Lines |> Array.exists (fun (_, line) -> line.Contains "WebApplication"))

                    let sdk = if web then "Microsoft.NET.Sdk.Web" else "Microsoft.NET.Sdk"

                    project
                        name
                        sdk
                        "<PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>"
                        (saveFiles name files)

                let libraryFiles = library |> List.collect snd
                let libraryName = $"files-{language}"
                project libraryName "Microsoft.NET.Sdk" "" (saveFiles libraryName libraryFiles)

                let contextFile =
                    Path.Combine(root, ".build", "samples", "Context." + language).Replace('\\', '/')

                let openings = if language = "cs" then "using " else "open "

                let context =
                    [
                        yield!
                            File.ReadAllLines contextFile
                            |> Seq.filter (fun line -> line.StartsWith(openings, StringComparison.Ordinal))
                        if language = "fs" then
                            for file in libraryFiles do
                                $"open {Path.GetFileNameWithoutExtension file.Title}"
                    ]

                // A program's own modules stay with that program.
                let modules =
                    programs
                    |> List.collect snd
                    |> List.map (fun file -> $"open {Path.GetFileNameWithoutExtension file.Title}")

                let fragmentsName = $"fragments-{language}"

                let fragmentFiles =
                    [
                        for sample in fragments do
                            let earlier =
                                samples
                                |> List.filter (fun other ->
                                    other.Page = sample.Page
                                    && other.Language = language
                                    && fst other.Lines[0] < fst sample.Lines[0])
                                |> List.collect (fun other -> split other Opening |> Array.map snd |> List.ofArray)
                                |> List.except (context @ modules)
                                |> List.distinct

                            let file, text = fragment root context earlier sample
                            save $"{fragmentsName}/{file}" (lines text)
                            file
                    ]

                // A fragment may declare a name that only the next one uses, or await nothing.
                let settings =
                    "<PropertyGroup><OutputType>Library</OutputType><NoWarn>$(NoWarn);CS0168;CS0219;CS1998;CS8321</NoWarn></PropertyGroup>"
                    + $"<ItemGroup><ProjectReference Include=\"../{libraryName}/{libraryName}.{language}proj\" /></ItemGroup>"

                project fragmentsName "Microsoft.NET.Sdk.Web" settings (contextFile :: fragmentFiles)
        ]

    save "Directory.Build.props" properties

    save
        "Samples.slnx"
        (lines
            [
                "<Solution>"
                for path in projects do
                    $"  <Project Path=\"{path}\" />"
                "</Solution>"
            ])

    printfn "Found %d samples in %d projects." samples.Length projects.Length
    Path.Combine(output, "Samples.slnx")
