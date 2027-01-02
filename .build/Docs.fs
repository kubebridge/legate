// SPDX-License-Identifier: Apache-2.0
// Builds the public site into artifacts/pages: site/ as it is, plus /docs/ from the Markdown listed in
// Docs/nav.json and an API reference from the Release assemblies and their XML comments.
module Docs

open System
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Net
open System.Reflection
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Xml.Linq
open Markdig
open Markdig.Extensions.AutoIdentifiers
open Markdig.Extensions.Tables
open Markdig.Renderers
open Markdig.Renderers.Html
open Markdig.Renderers.Html.Inlines
open Markdig.Syntax
open Markdig.Syntax.Inlines

let private siteUrl = "https://legate.kubebridge.com/"
let private repository = "https://github.com/kubebridge/legate"

let private escape (text: string) = WebUtility.HtmlEncode text
let private fragments (parts: string seq) = String.Join("", parts)

/// Lets a long name wrap at its dots, colons and capitals instead of anywhere.
let private breakable (text: string) =
    if text.Length < 20 then
        escape text
    else
        Regex.Replace(escape text, @"(?<=[a-z0-9])(?=[A-Z])|(?<=[\w>][.:/_])(?=[\w&{])", "<wbr>")

type private Heading =
    {
        Level: int
        Id: string
        Title: string
    }

type private Page =
    {
        /// Path below /docs/, with forward slashes.
        Path: string
        Title: string
        Description: string
        Body: string
        Headings: Heading list
        /// The Markdown file, or null for a generated page.
        Source: string
        Wide: bool
        /// Heading id, heading title and plain text of each part, for search.
        Sections: (string * string * string) list
    }

// ---------------------------------------------------------------------------
// Code colouring: k = keyword, s = string, f = call or command, c = comment.

module private Code =
    let private words (text: string) = HashSet<string>(text.Split(' '))

    let private csharp =
        words
            "abstract as async await base bool break byte case catch char class const continue decimal default delegate do double else enum event extern false finally fixed float for foreach get if implicit in init int interface internal is lock long namespace new not null object operator or out override params partial private protected public readonly record ref required return sbyte sealed set short sizeof static string struct switch this throw true try typeof uint ulong using var virtual void when where while with yield"

    let private fsharp =
        words
            "abstract and as assert begin class default do done downcast elif else end exception extern false finally for fun function global if in inherit inline interface internal lazy let match member module mutable namespace new not null of open or override private public rec return static struct task taskSeq then to true try type upcast use val void when while with yield async"

    let private javascript =
        words
            "async await break case catch class const continue default else export false finally for function if import in let new null of return switch this throw true try typeof undefined var while"

    let private sql =
        words
            "select from where insert into values update set delete create table schema index drop alter grant revoke on to and or not null primary key references order by limit join left as in is unique default begin commit database user role with password all privileges usage"

    let private quoted = "\"(?:\\\\.|[^\"\\\\\\n])*\""
    let private tripled = "\\$*\"\"\"[\\s\\S]*?\"\"\""

    let private family (language: string) =
        match language with
        | "csharp"
        | "fsharp" ->
            $@"(?<c>//[^\n]*|/\*[\s\S]*?\*/|\(\*[\s\S]*?\*\))|(?<s>{tripled}|[$@]*{quoted}|'(?:\\.|[^'\\\n])')|(?<w>[A-Za-z_]\w*)(?<call>(?:<[\w, <>.?\[\]]*>)?\()?"
        | "json" -> $@"(?<c>//[^\n]*)|(?<k>{quoted}(?=\s*:)|\b(?:true|false|null)\b)|(?<s>{quoted})"
        | "yaml" -> $@"(?<c>(?<![^\s])#[^\n]*)|(?<k>(?m:^[ \t-]*)[\w./-]+(?=:(?:\s|$)))|(?<s>{quoted}|'[^'\n]*')"
        | "xml" -> $@"(?<c><!--[\s\S]*?-->)|(?<k></?[\w:.-]+|/?>)|(?<s>{quoted})"
        | "bash"
        | "powershell"
        | "dockerfile" ->
            $@"(?<c>(?<![^\s])#[^\n]*)|(?<s>{quoted}|'[^'\n]*')|(?<k>\$(?:env:)?\w+|\$\{{[^}}\n]*\}}|(?<=\s)--?[A-Za-z][\w-]*)|(?<f>(?m:^[ \t]*)[A-Za-z][\w.-]*(?=\s|$))"
        | "javascript" ->
            $@"(?<c>//[^\n]*|/\*[\s\S]*?\*/)|(?<s>`[^`]*`|{quoted}|'(?:\\.|[^'\\\n])*')|(?<w>[A-Za-z_$][\w$]*)(?<call>\()?"
        | "sql" -> $@"(?<c>--[^\n]*)|(?<s>'[^'\n]*')|(?<w>[A-Za-z_]\w*)"
        | _ -> "(?!)"

    let colour (language: string) (code: string) =
        let output = StringBuilder()
        let mutable from = 0

        let span kind (text: string) =
            output.Append($"<span class=\"{kind}\">{escape text}</span>") |> ignore

        for hit in Regex.Matches(code, family language) do
            output.Append(escape (code.Substring(from, hit.Index - from))) |> ignore
            from <- hit.Index + hit.Length

            let kind =
                [ "c"; "s"; "k"; "f" ] |> List.tryFind (fun name -> hit.Groups[name].Success)

            match kind with
            | Some kind -> span kind hit.Value
            | None ->
                let word = hit.Groups["w"].Value
                let rest = hit.Value.Substring word.Length

                let keyword =
                    match language with
                    | "csharp" -> csharp.Contains word
                    | "fsharp" -> fsharp.Contains word
                    | "javascript" -> javascript.Contains word
                    | _ -> sql.Contains(word.ToLowerInvariant())

                if keyword then span "k" word
                elif rest <> "" then span "f" word
                else output.Append(escape word) |> ignore

                output.Append(escape rest) |> ignore

        output.Append(escape (code.Substring from)).ToString()

    let block (language: string) (title: string) (code: string) =
        let caption =
            if String.IsNullOrEmpty title then
                ""
            else
                $"<figcaption>{escape title}</figcaption>"

        let shown = colour language (code.TrimEnd())
        $"<figure class=\"code\" data-lang=\"{escape language}\">{caption}<pre tabindex=\"0\"><code>{shown}</code></pre></figure>\n"

// ---------------------------------------------------------------------------
// API reference

module private Api =
    type Entry =
        {
            Type: Type
            Package: string
            Name: string
            Url: string
            Kind: string
            Summary: string
        }

    let private keywords =
        dict
            [
                "System.String", "string"
                "System.Boolean", "bool"
                "System.Int32", "int"
                "System.Int64", "long"
                "System.Double", "double"
                "System.Single", "float"
                "System.Decimal", "decimal"
                "System.Byte", "byte"
                "System.Char", "char"
                "System.Object", "object"
                "System.Void", "void"
                "Microsoft.FSharp.Core.Unit", "void"
            ]

    let private bare (name: string) = name.Split('`')[0]

    let private displayName (t: Type) =
        let arguments = t.GetGenericArguments()

        if arguments.Length = 0 then
            bare t.Name
        else
            let names = arguments |> Array.map (fun argument -> argument.Name)
            $"""{bare t.Name}<{String.Join(", ", names)}>"""

    let private attribute name (data: IList<CustomAttributeData>) =
        data |> Seq.tryFind (fun item -> item.AttributeType.FullName = name)

    let private has name data = (attribute name data).IsSome

    // The compiler's nullability marks: 2 means the outermost reference may be null.
    let private mayBeNull (data: IList<CustomAttributeData>) (owner: MemberInfo) =
        let first (item: CustomAttributeData) =
            match item.ConstructorArguments[0].Value with
            | :? byte as flag -> flag
            | :? IReadOnlyCollection<CustomAttributeTypedArgument> as flags when flags.Count > 0 ->
                unbox<byte> (Seq.head flags).Value
            | _ -> 0uy

        let context (source: MemberInfo) =
            source.GetCustomAttributesData()
            |> attribute "System.Runtime.CompilerServices.NullableContextAttribute"

        let mark =
            attribute "System.Runtime.CompilerServices.NullableAttribute" data
            |> Option.orElseWith (fun () -> context owner)
            |> Option.orElseWith (fun () ->
                if isNull owner.DeclaringType then
                    None
                else
                    context owner.DeclaringType)

        mark |> Option.exists (fun item -> first item = 2uy)

    /// The id the compiler gives a type inside an XML comment member name.
    let rec private typeId (t: Type) : string =
        if t.IsByRef then
            typeId (t.GetElementType()) + "@"
        elif t.IsArray then
            typeId (t.GetElementType()) + "[]"
        elif t.IsGenericParameter then
            (if isNull t.DeclaringMethod then "`" else "``")
            + string t.GenericParameterPosition
        elif t.IsGenericType then
            let arguments = t.GetGenericArguments() |> Array.map typeId
            let name = t.GetGenericTypeDefinition().FullName.Replace('+', '.')
            $"""{Regex.Replace(name, "`[0-9]+", "")}{{{String.Join(",", arguments)}}}"""
        else
            t.FullName.Replace('+', '.')

    let private methodId (m: MethodBase) =
        let arity =
            if m.IsGenericMethod then
                $"``{m.GetGenericArguments().Length}"
            else
                ""

        let parameters = m.GetParameters() |> Array.map (fun p -> typeId p.ParameterType)

        let list =
            if parameters.Length = 0 then
                ""
            else
                $"""({String.Join(",", parameters)})"""

        $"""M:{m.DeclaringType.FullName.Replace('+', '.')}.{m.Name.Replace(".ctor", "#ctor")}{arity}{list}"""

    type Reference(root: string) =
        let packages =
            Directory.GetFiles(Path.Combine(root, "src"), "*.fsproj", SearchOption.AllDirectories)
            |> Array.filter (fun project -> not ((File.ReadAllText project).Contains "<IsPackable>false"))
            |> Array.map (fun project ->
                let name = Path.GetFileNameWithoutExtension project
                name, Path.Combine(Path.GetDirectoryName project, "bin", "Release", "net10.0", name + ".dll"))
            |> Array.sortBy fst

        do
            for name, file in packages do
                if not (File.Exists file) then
                    failwith $"No Release build of {name}. Run the Docs target without -s."

        let context =
            let runtime = Path.GetDirectoryName(typeof<obj>.Assembly.Location)

            let web =
                Path.Combine(
                    Path.GetDirectoryName(Path.GetDirectoryName runtime),
                    "Microsoft.AspNetCore.App",
                    Path.GetFileName runtime
                )

            let folders =
                [
                    yield! packages |> Seq.map (snd >> Path.GetDirectoryName)
                    // Test projects carry every third-party assembly the packages reference.
                    yield!
                        Directory.GetDirectories(Path.Combine(root, "tests"))
                        |> Seq.map (fun folder -> Path.Combine(folder, "bin", "Release", "net10.0"))
                    runtime
                    web
                ]

            let files =
                folders
                |> Seq.filter Directory.Exists
                |> Seq.collect (fun folder -> Directory.GetFiles(folder, "*.dll"))
                |> Seq.distinctBy Path.GetFileName

            new MetadataLoadContext(PathAssemblyResolver files, "System.Private.CoreLib")

        let comments =
            let all = Dictionary<string, string>()

            for _, file in packages do
                for item in (XDocument.Load(Path.ChangeExtension(file, ".xml"))).Descendants(XName.Get "member") do
                    let inner = item.Nodes() |> Seq.map string |> fragments
                    // F# escapes the tags of a comment that starts with plain text. Put them back.
                    let tags =
                        "see|c|b|param|paramref|typeparam|typeparamref|returns|exception|remarks|para|list|item|term|description|code"

                    let restored =
                        Regex.Replace(
                            inner,
                            $"&lt;(/?(?:{tags})\\b(?:(?!&gt;).)*)&gt;",
                            (fun (hit: Match) -> $"""<{hit.Groups[1].Value.Replace("&quot;", "\"")}>"""),
                            RegexOptions.Singleline
                        )

                    all[item.Attribute(XName.Get "name").Value] <-
                        Regex.Replace(restored, @"\s*\(issues? #?\d+(?:[^()]*)\)", "")

            all

        let comment id =
            match comments.TryGetValue id with
            | true, text -> text
            | _ -> ""

        let kindOf (t: Type) =
            let rec isException (t: Type) =
                not (isNull t) && (t.FullName = "System.Exception" || isException t.BaseType)

            if t.IsEnum then
                "Enum"
            elif t.IsInterface then
                "Interface"
            elif t.IsValueType then
                "Struct"
            elif isException t then
                "Exception"
            elif not (isNull t.BaseType) && t.BaseType.FullName = "System.MulticastDelegate" then
                "Delegate"
            elif t.IsAbstract && t.IsSealed then
                "Static class"
            else
                "Class"

        let types =
            packages
            |> Array.collect (fun (package, file) ->
                context.LoadFromAssemblyPath(file).GetExportedTypes()
                |> Array.filter (fun t ->
                    t.Name <> "Tags"
                    && t.Name <> "AssemblyInfo"
                    && Regex.IsMatch(t.Name, @"^[\w`]+$"))
                |> Array.map (fun t -> package, t))

        let url (t: Type) =
            $"""api/{t.FullName.Replace('+', '.').Replace('`', '-')}.html"""

        let known = types |> Seq.map (fun (_, t) -> t.FullName.Replace('+', '.'), t) |> dict

        // Overrides and generated equality say nothing about the type.
        let noise =
            HashSet<string>(
                [
                    "Equals"
                    "GetHashCode"
                    "ToString"
                    "CompareTo"
                    "GetType"
                ]
            )

        let visible =
            BindingFlags.Public
            ||| BindingFlags.Instance
            ||| BindingFlags.Static
            ||| BindingFlags.DeclaredOnly

        let methods (t: Type) =
            t.GetMethods visible
            |> Array.filter (fun m -> not m.IsSpecialName && not (noise.Contains m.Name))
            |> Array.sortBy (fun m -> m.Name)

        let properties (t: Type) =
            t.GetProperties visible |> Array.sortBy (fun p -> p.Name)

        let fields (t: Type) =
            t.GetFields visible |> Array.filter (fun f -> not f.IsSpecialName)

        /// Extension methods by the type they extend, which is where a C# reader looks for them.
        let extensions =
            types
            |> Array.collect (fun (_, owner) -> methods owner)
            |> Array.filter (fun m ->
                has "System.Runtime.CompilerServices.ExtensionAttribute" (m.GetCustomAttributesData()))
            |> Array.groupBy (fun m -> (Array.head (m.GetParameters())).ParameterType.FullName)
            |> dict

        let extending (t: Type) =
            match extensions.TryGetValue t.FullName with
            | true, found -> found |> Array.distinctBy (fun m -> m.Name) |> Array.sortBy (fun m -> m.Name)
            | _ -> [||]

        /// Simple names that code in the guides can use: Type and Type.Member.
        let names =
            let found = Dictionary<string, string>()
            let clashes = HashSet<string>()

            let add name target =
                if not (found.TryAdd(name, target)) then
                    clashes.Add name |> ignore

            for _, t in types do
                let name = bare t.Name
                add name (url t)

                let members =
                    [
                        yield! methods t |> Seq.map (fun m -> m.Name)
                        yield! properties t |> Seq.map (fun p -> p.Name)
                        yield! fields t |> Seq.map (fun f -> f.Name)
                    ]

                for item in Seq.distinct members do
                    add $"{name}.{item}" $"{url t}#{item}"

                for m in extending t do
                    if not (List.contains m.Name members) then
                        add $"{name}.{m.Name}" $"{url m.DeclaringType}#{m.Name}"

            for name in clashes do
                found.Remove name |> ignore

            found

        /// A type as linked C#.
        let rec show (t: Type) : string =
            if t.IsByRef then
                show (t.GetElementType())
            elif t.IsArray then
                show (t.GetElementType()) + "[]"
            elif t.IsGenericParameter then
                escape t.Name
            else
                let name = if isNull t.FullName then t.Name else t.FullName

                let definition =
                    if t.IsGenericType then
                        t.GetGenericTypeDefinition().FullName
                    else
                        name

                if definition = "System.Nullable`1" then
                    show (t.GetGenericArguments()[0]) + "?"
                else
                    let shown =
                        match keywords.TryGetValue name with
                        | true, keyword -> $"<span class=\"k\">{keyword}</span>"
                        | _ ->
                            match known.TryGetValue(definition.Replace('+', '.')) with
                            | true, target -> $"<a href=\"../{url target}\">{escape (bare t.Name)}</a>"
                            | _ -> escape (bare t.Name)

                    if t.IsGenericType then
                        let arguments = t.GetGenericArguments() |> Array.map show
                        $"""{shown}&lt;{String.Join(", ", arguments)}&gt;"""
                    else
                        shown

        let keyword text = $"<span class=\"k\">{text}</span> "

        let nullable (t: Type) data owner =
            if not t.IsValueType && not t.IsGenericParameter && mayBeNull data owner then
                "?"
            else
                ""

        let literal (value: obj) =
            match value with
            | null -> "<span class=\"k\">default</span>"
            | :? string as text -> $"<span class=\"s\">\"{escape text}\"</span>"
            | :? bool as flag ->
                if flag then
                    "<span class=\"k\">true</span>"
                else
                    "<span class=\"k\">false</span>"
            | other -> escape (string other)

        let parameters (m: MethodBase) =
            let extension =
                has "System.Runtime.CompilerServices.ExtensionAttribute" (m.GetCustomAttributesData())

            let shown =
                m.GetParameters()
                |> Array.mapi (fun index p ->
                    let data = p.GetCustomAttributesData()

                    let prefix =
                        if index = 0 && extension then keyword "this"
                        elif p.IsOut then keyword "out"
                        elif p.ParameterType.IsByRef then keyword "ref"
                        else ""

                    let value =
                        if p.HasDefaultValue then
                            " = " + literal p.RawDefaultValue
                        else
                            ""

                    $"{prefix}{show p.ParameterType}{nullable p.ParameterType data m} {escape p.Name}{value}")

            if shown.Length = 0 then
                "()"
            elif shown.Length = 1 then
                $"({shown[0]})"
            else
                let lines = String.Join(",\n    ", shown)
                $"(\n    {lines})"

        let generics (m: MethodInfo) =
            if m.IsGenericMethod then
                let names = m.GetGenericArguments() |> Array.map (fun argument -> argument.Name)
                $"""&lt;{String.Join(", ", names)}&gt;"""
            else
                ""

        let modifiers (m: MethodBase) =
            if m.DeclaringType.IsInterface then ""
            elif m.IsStatic then keyword "public" + keyword "static"
            elif m.IsAbstract then keyword "public" + keyword "abstract"
            else keyword "public"

        /// The prose of a comment, as HTML.
        let prose (xml: string) =
            let link (target: string) =
                let id = target.Substring(target.IndexOf ':' + 1).Split('(')[0]
                let short (name: string) = (bare name).Split('.') |> Array.last

                match known.TryGetValue id with
                | true, t -> $"<a href=\"../{url t}\"><code>{escape (displayName t)}</code></a>"
                | _ ->
                    let cut = id.LastIndexOf '.'
                    let owner = if cut > 0 then id.Substring(0, cut) else ""
                    let name = id.Substring(cut + 1)

                    match known.TryGetValue owner with
                    | true, t ->
                        let target = $"{bare t.Name}.{name}"

                        match names.TryGetValue target with
                        | true, address -> $"<a href=\"../{address}\"><code>{escape target}</code></a>"
                        | _ -> $"<code>{escape target}</code>"
                    | _ -> $"<code>{escape (short id)}</code>"

            let replace (pattern: string) (by: Match -> string) (text: string) =
                Regex.Replace(text, pattern, MatchEvaluator by, RegexOptions.Singleline)

            xml
            |> replace @"<see cref=""([^""]+)""\s*(?:/>|>.*?</see>)" (fun hit -> link hit.Groups[1].Value)
            |> replace @"<see langword=""([^""]+)""\s*/>" (fun hit -> $"<code>{hit.Groups[1].Value}</code>")
            |> replace @"<see href=""([^""]+)""\s*/>" (fun hit ->
                $"<a href=\"{hit.Groups[1].Value}\">{hit.Groups[1].Value}</a>")
            |> replace @"<(?:type)?paramref name=""([^""]+)""\s*/>" (fun hit -> $"<code>{hit.Groups[1].Value}</code>")
            |> replace @"<c>(.*?)</c>" (fun hit ->
                let text = WebUtility.HtmlDecode hit.Groups[1].Value

                match names.TryGetValue text with
                | true, address -> $"<a href=\"../{address}\"><code>{escape text}</code></a>"
                | _ -> $"<code>{hit.Groups[1].Value}</code>")
            |> replace @"<list type=""table"">|<list[^>]*>" (fun _ -> "<ul>")
            |> replace @"</list>" (fun _ -> "</ul>")
            |> replace @"<item>\s*(?:<term>(.*?)</term>)?\s*(?:<description>(.*?)</description>)?\s*</item>" (fun hit ->
                let term = hit.Groups[1].Value
                let lead = if term = "" then "" else $"<strong>{term}</strong> "
                $"<li>{lead}{hit.Groups[2].Value}</li>")
            |> replace @"</?(?:para|summary|remarks)>" (fun _ -> "\n")
            |> replace @"<(/?)(?!/?(?:a|code|ul|li|strong|b)\b)([A-Za-z][^>]*)>" (fun hit ->
                $"&lt;{hit.Groups[1].Value}{hit.Groups[2].Value}&gt;")
            |> fun text -> text.Trim()

        let part (tag: string) (xml: string) =
            Regex.Matches(xml, $@"<{tag}(?:\s+(?:name|cref)=""([^""]*)"")?\s*>(.*?)</{tag}>", RegexOptions.Singleline)
            |> Seq.map (fun hit -> hit.Groups[1].Value, hit.Groups[2].Value)
            |> List.ofSeq

        let summary (xml: string) =
            Regex.Replace(xml, @"<(param|returns|exception|typeparam)\b[^>]*>.*?</\1>", "", RegexOptions.Singleline)
            |> prose

        let details xml =
            let row name text = $"<dt>{name}</dt><dd>{prose text}</dd>"

            let group title rows =
                if List.isEmpty rows then
                    ""
                else
                    $"<h4>{title}</h4><dl>{fragments rows}</dl>"

            let exceptions =
                part "exception" xml
                |> List.map (fun (name, text) -> row (prose $"<see cref=\"{name}\"/>") text)

            [
                group
                    "Parameters"
                    (part "param" xml
                     |> List.map (fun (name, text) -> row $"<code>{name}</code>" text))
                match part "returns" xml with
                | (_, text) :: _ -> $"<h4>Returns</h4><p>{prose text}</p>"
                | [] -> ""
                group "Throws" exceptions
            ]
            |> fragments

        let memberBlock (id: string) (title: string) (signature: string) xml =
            let text = summary xml
            let body = if text = "" then "" else $"<p>{text}</p>"

            $"<section class=\"member\"><h3 id=\"{id}\">{escape title}</h3><pre class=\"sig\" tabindex=\"0\"><code>{signature}</code></pre>{body}{details xml}</section>\n"

        let declaration (t: Type) =
            let name = escape (displayName t)

            let bases =
                [
                    if
                        not (isNull t.BaseType)
                        && not t.IsValueType
                        && t.BaseType.FullName <> "System.Object"
                    then
                        t.BaseType
                    yield!
                        t.GetInterfaces()
                        |> Seq.filter (fun i ->
                            i.IsPublic
                            && not (
                                Regex.IsMatch(
                                    i.Name,
                                    "^(IStructural|IComparable|IEquatable|ISerializable|IFormattable|IConvertible|ISpanFormattable)"
                                )
                            ))
                ]

            let kind =
                match kindOf t with
                | "Enum" -> keyword "enum"
                | "Interface" -> keyword "interface"
                | "Struct" -> keyword "struct"
                | "Static class" -> keyword "static" + keyword "class"
                | _ when t.IsSealed -> keyword "sealed" + keyword "class"
                | _ when t.IsAbstract -> keyword "abstract" + keyword "class"
                | _ -> keyword "class"

            let list =
                if t.IsEnum || bases.IsEmpty then
                    ""
                else
                    " : " + String.Join(", ", bases |> List.map show)

            keyword "public" + kind + name + list

        let entries =
            types
            |> Array.map (fun (package, t) ->
                {
                    Type = t
                    Package = package
                    Name = displayName t
                    Url = url t
                    Kind = kindOf t
                    Summary = summary (comment ("T:" + t.FullName.Replace('+', '.')))
                })
            |> Array.sortBy (fun entry -> entry.Package, entry.Name)

        member _.Names = names :> IReadOnlyDictionary<string, string>

        member _.Pages() : Page list =
            let plain (html: string) =
                Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", "")), @"\s+", " ").Trim()

            // The first sentence is enough for a list and for a search engine.
            let first (text: string) =
                let hit = Regex.Match(text, @"^.*?[^.\s]{2}\.(?=\s|$)")
                if hit.Success then hit.Value else text

            let page (entry: Entry) =
                let t = entry.Type
                let ids = Dictionary<string, int>()

                let unique name =
                    let seen =
                        match ids.TryGetValue name with
                        | true, count -> count + 1
                        | _ -> 1

                    ids[name] <- seen
                    if seen = 1 then name else $"{name}-{seen}"

                let headings = List<Heading>()

                let group title (blocks: (string * string * (string -> string)) array) =
                    if blocks.Length = 0 then
                        ""
                    else
                        let id = unique ((title: string).ToLowerInvariant())
                        headings.Add { Level = 2; Id = id; Title = title }

                        let shown =
                            blocks
                            |> Array.map (fun (name, label, render) ->
                                let anchor = unique name

                                if anchor = name then
                                    headings.Add
                                        {
                                            Level = 3
                                            Id = anchor
                                            Title = label
                                        }

                                render anchor)

                        $"<h2 id=\"{id}\">{title}</h2>\n{fragments shown}"

                // F# keeps the primary constructor's parameter comments on the type.
                let given = part "param" (comment ("T:" + t.FullName.Replace('+', '.')))

                let constructorComment (m: MethodBase) =
                    match comment (methodId m) with
                    | "" ->
                        let names = m.GetParameters() |> Array.map (fun p -> p.Name)

                        given
                        |> List.filter (fun (name, _) -> Array.contains name names)
                        |> List.map (fun (name, text) -> $"<param name=\"{name}\">{text}</param>")
                        |> fragments
                    | text -> text

                let constructors =
                    t.GetConstructors(BindingFlags.Public ||| BindingFlags.Instance)
                    |> Array.map (fun m ->
                        let signature = keyword "public" + escape (bare t.Name) + parameters m
                        let label = bare t.Name
                        label, label, (fun id -> memberBlock id label signature (constructorComment m)))

                let propertyBlocks =
                    properties t
                    |> Array.map (fun p ->
                        let accessor = if isNull p.GetMethod then p.SetMethod else p.GetMethod
                        let writable = not (isNull p.SetMethod) && p.SetMethod.IsPublic
                        let access = if writable then "{ get; set; }" else "{ get; }"
                        let optional = nullable p.PropertyType (p.GetCustomAttributesData()) p

                        let signature =
                            $"{modifiers accessor}{show p.PropertyType}{optional} {escape p.Name} {access}"

                        let xml = comment $"P:{t.FullName.Replace('+', '.')}.{p.Name}"
                        // An auto-property's comment lands on its hidden field.
                        let xml =
                            if xml = "" then
                                comment $"F:{t.FullName.Replace('+', '.')}.{p.Name}@"
                            else
                                xml

                        p.Name, p.Name, (fun id -> memberBlock id p.Name signature xml))

                let methodBlocks =
                    methods t
                    |> Array.map (fun m ->
                        let signature =
                            $"{modifiers m}{show m.ReturnType}{nullable m.ReturnType (m.ReturnParameter.GetCustomAttributesData()) m} <span class=\"f\">{escape m.Name}</span>{generics m}{parameters m}"

                        m.Name, m.Name, (fun id -> memberBlock id m.Name signature (comment (methodId m))))

                // A constant in an F# module is filed as a property.
                let fieldComment (f: FieldInfo) =
                    [ "F"; "P" ]
                    |> List.map (fun kind -> comment $"{kind}:{t.FullName.Replace('+', '.')}.{f.Name}")
                    |> List.tryFind (fun text -> text <> "")
                    |> Option.defaultValue ""

                let fieldBlocks =
                    fields t
                    |> Array.map (fun f ->
                        let value =
                            if f.IsLiteral then
                                " = " + literal (f.GetRawConstantValue())
                            else
                                ""

                        let signature =
                            if t.IsEnum then
                                $"{escape f.Name}{value}"
                            else
                                let constant = if f.IsLiteral then keyword "const" else keyword "static"
                                $"""{keyword "public"}{constant}{show f.FieldType} {escape f.Name}{value}"""

                        f.Name, f.Name, (fun id -> memberBlock id f.Name signature (fieldComment f)))

                let extensionList =
                    match extending t with
                    | [||] -> ""
                    | found ->
                        let id = unique "extension-methods"

                        headings.Add
                            {
                                Level = 2
                                Id = id
                                Title = "Extension methods"
                            }

                        let rows =
                            found
                            |> Array.map (fun m ->
                                let text = first (plain (summary (comment (methodId m))))
                                $"<li><a href=\"../{url m.DeclaringType}#{m.Name}\">{breakable m.Name}</a> <span>{escape text}</span></li>\n")

                        $"<h2 id=\"{id}\">Extension methods</h2>\n<ul class=\"types\">\n{fragments rows}</ul>\n"

                let body =
                    [
                        $"<p class=\"meta\"><span>{entry.Kind}</span> in <code>{escape t.Namespace}</code>, from the <a href=\"https://www.nuget.org/packages/{entry.Package}\">{entry.Package}</a> package</p>\n"
                        if entry.Summary <> "" then
                            $"<p>{entry.Summary}</p>\n"
                        $"<pre class=\"sig\" tabindex=\"0\"><code>{declaration t}</code></pre>\n"
                        extensionList
                        group "Constructors" constructors
                        group (if t.IsEnum then "Values" else "Fields") fieldBlocks
                        group "Properties" propertyBlocks
                        group "Methods" methodBlocks
                    ]
                    |> fragments

                let members =
                    headings |> Seq.filter (fun h -> h.Level = 3) |> Seq.map (fun h -> h.Title)

                {
                    Path = entry.Url
                    Title = entry.Name
                    Description = first (plain entry.Summary)
                    Body = body
                    Headings = List.ofSeq headings
                    Source = null
                    Wide = false
                    Sections =
                        [
                            "", "", first (plain entry.Summary) + " " + String.Join(" ", members)
                        ]
                }

            let index =
                let order =
                    [
                        "Class", "Classes"
                        "Static class", "Static classes"
                        "Interface", "Interfaces"
                        "Struct", "Structs"
                        "Enum", "Enums"
                        "Delegate", "Delegates"
                        "Exception", "Exceptions"
                    ]

                let groups = entries |> Array.groupBy (fun entry -> entry.Package)

                let list (package: string, items: Entry array) =
                    let kinds =
                        order
                        |> List.map (fun (kind, title) ->
                            match items |> Array.filter (fun item -> item.Kind = kind) with
                            | [||] -> ""
                            | found ->
                                let rows =
                                    found
                                    |> Array.map (fun item ->
                                        $"<li><a href=\"../{item.Url}\">{breakable item.Name}</a> <span>{escape (first (plain item.Summary))}</span></li>\n")

                                $"<h3>{title}</h3><ul class=\"types\">\n{fragments rows}</ul>\n")

                    let id = package.ToLowerInvariant().Replace('.', '-')
                    $"<section class=\"package\"><h2 id=\"{id}\">{package}</h2>\n{fragments kinds}</section>\n"

                {
                    Path = "api/index.html"
                    Title = "API reference"
                    Description =
                        "Every public type in the Legate packages, generated from the source comments of the current release build."
                    Body = $"<div class=\"filter\"></div>\n{groups |> Array.map list |> fragments}"
                    Headings =
                        groups
                        |> Array.map (fun (package, _) ->
                            {
                                Level = 2
                                Id = package.ToLowerInvariant().Replace('.', '-')
                                Title = package
                            })
                        |> List.ofArray
                    Source = null
                    Wide = true
                    Sections =
                        [
                            "", "", "Every public type in the Legate packages."
                        ]
                }

            index :: (entries |> Array.map page |> List.ofArray)

        interface IDisposable with
            member _.Dispose() = context.Dispose()

// ---------------------------------------------------------------------------
// Markdown

module private Guide =
    let rec private inlineText (item: Inline) : string =
        match item with
        | :? LiteralInline as literal -> literal.Content.ToString()
        | :? CodeInline as code -> code.Content
        | :? LineBreakInline -> " "
        | :? HtmlEntityInline as entity -> entity.Transcoded.ToString()
        | :? ContainerInline as container -> container |> Seq.map inlineText |> fragments
        | _ -> ""

    let private leafText (block: LeafBlock) =
        match block with
        | :? HtmlBlock -> ""
        | :? CodeBlock as code -> code.Lines.ToString()
        | _ when isNull block.Inline -> ""
        | _ -> inlineText block.Inline

    let private blockText (block: Block) =
        match block with
        | :? LeafBlock as leaf -> leafText leaf
        | :? ContainerBlock as container -> container.Descendants<LeafBlock>() |> Seq.map leafText |> String.concat " "
        | _ -> ""

    type private CodeRenderer(show: CodeBlock -> string) =
        inherit HtmlObjectRenderer<CodeBlock>()

        override _.Write(renderer: HtmlRenderer, block: CodeBlock) =
            renderer.Write(show block: string) |> ignore

    type private NameRenderer(names: IReadOnlyDictionary<string, string>) =
        inherit HtmlObjectRenderer<CodeInline>()

        override _.Write(renderer: HtmlRenderer, code: CodeInline) =
            let rec linked (parent: ContainerInline) =
                not (isNull parent) && (parent :? LinkInline || linked parent.Parent)

            let shown = $"<code>{breakable code.Content}</code>"
            let name = Regex.Replace(code.Content, @"(?:<[^>]*>)?(?:\(.*\))?$", "")

            match names.TryGetValue name with
            | true, address when not (linked code.Parent) ->
                renderer.Write($"<a class=\"name\" href=\"{address}\">{shown}</a>": string)
                |> ignore
            | _ -> renderer.Write(shown: string) |> ignore

    type private SectionRenderer() =
        inherit HtmlObjectRenderer<HeadingBlock>()

        override _.Write(renderer: HtmlRenderer, block: HeadingBlock) =
            let id = block.GetAttributes().Id
            renderer.Write($"<h{block.Level} id=\"{id}\">": string) |> ignore
            renderer.WriteLeafInline block |> ignore

            renderer.Write(
                $" <a class=\"anchor\" href=\"#{id}\" aria-label=\"Link to this section\">#</a></h{block.Level}>\n"
                : string
            )
            |> ignore

    type private ImageRenderer(images: string) =
        inherit HtmlObjectRenderer<LinkInline>()
        let links = LinkInlineRenderer()

        override _.Write(renderer: HtmlRenderer, link: LinkInline) =
            if link.IsImage && link.Url.EndsWith(".svg", StringComparison.Ordinal) then
                // Drawn inline so that the diagram follows the theme. name.tall.svg is the version for phones.
                let file = Path.Combine(images, link.Url)
                let tall = Path.ChangeExtension(file, ".tall.svg")
                let label = escape (inlineText link)

                let draw (path: string) shape =
                    let svg = File.ReadAllText(path).Trim()
                    svg.Replace("<svg ", $"<svg class=\"{shape}\" role=\"img\" aria-label=\"{label}\" ")

                if not (File.Exists file) then
                    failwith $"Missing diagram: {link.Url}"

                let shapes =
                    if File.Exists tall then
                        draw file "flat" + draw tall "tall"
                    else
                        draw file "only"

                renderer.Write($"<span class=\"diagram\">{shapes}</span>": string) |> ignore
            else
                (links :> IMarkdownObjectRenderer).Write(renderer, link)

    let private pipeline =
        MarkdownPipelineBuilder()
            .UsePipeTables()
            .UseAutoIdentifiers(AutoIdentifierOptions.GitHub)
            .UseAlertBlocks(fun renderer kind ->
                let name = kind.ToString().ToLowerInvariant()
                let title = Char.ToUpperInvariant(name[0]).ToString() + name.Substring 1

                renderer.Write($"<p class=\"markdown-alert-title\">{title}</p>\n": string)
                |> ignore)
            .Build()

    let private option name (block: FencedCodeBlock) =
        let hit =
            Regex.Match((if isNull block.Arguments then "" else block.Arguments), name + "=\"([^\"]+)\"")

        if hit.Success then hit.Groups[1].Value else ""

    let read (root: string) (published: HashSet<string>) names (file: string) : Page =
        let folder = Path.Combine(root, "Docs")
        let source = Path.Combine(folder, file)

        if not (File.Exists source) then
            failwith $"Docs/nav.json lists a missing file: {file}"

        let document = Markdown.Parse(File.ReadAllText source, pipeline)

        let title =
            match document |> Seq.tryHead with
            | Some(:? HeadingBlock as heading) when heading.Level = 1 -> blockText heading
            | _ -> failwith $"Docs/{file} must start with one '# Title'."

        document.RemoveAt 0

        // Links: other pages, files in the repository, or somewhere else.
        for link in document.Descendants<LinkInline>() do
            let hit = Regex.Match(link.Url, @"^([^#?:]+)(#.*)?$")

            if hit.Success && not link.IsImage then
                let path, anchor = hit.Groups[1].Value, hit.Groups[2].Value
                let target = Path.GetFullPath(Path.Combine(folder, path))
                let name = Path.GetRelativePath(folder, target).Replace('\\', '/')

                if published.Contains name then
                    link.Url <- Path.ChangeExtension(name, ".html") + anchor
                elif Directory.Exists target || File.Exists target then
                    let shape = if Directory.Exists target then "tree" else "blob"
                    let inside = Path.GetRelativePath(root, target).Replace('\\', '/')
                    link.Url <- $"{repository}/{shape}/main/{inside}{anchor}"
                else
                    failwith $"Docs/{file} links to a missing file: {link.Url}"

        // Phones show each table row as a block, so every cell carries its column's name.
        let mutable wide = false

        for table in document.Descendants<Table>() do
            let rows = table |> Seq.cast<TableRow> |> List.ofSeq
            let columns = rows.Head |> Seq.map blockText |> Array.ofSeq
            wide <- wide || columns.Length > 3

            for row in rows.Tail do
                for index in 0 .. min row.Count columns.Length - 1 do
                    row[index].GetAttributes().AddProperty("data-label", columns[index])

        let hidden = HashSet<Block>()
        let blocks = document.Descendants<Block>() |> List.ofSeq

        for block in blocks do
            match block with
            | :? HtmlBlock as html when html.Lines.ToString().TrimStart().StartsWith("<!--", StringComparison.Ordinal) ->
                let index = html.Parent.IndexOf html

                if html.Lines.ToString().Contains "cards" && index + 1 < html.Parent.Count then
                    html.Parent[index + 1].GetAttributes().AddClass "cards"

                hidden.Add html |> ignore
            | _ -> ()

        for block in hidden do
            block.Parent.Remove block |> ignore

        // A sample in one language needs the same sample in the other, in the tab beside it.
        let paired (fences: FencedCodeBlock list) =
            let tabs = fences |> List.map (fun item -> item.Info, option "tab" item)

            for language, tab in tabs do
                let partner =
                    match language with
                    | "csharp" -> Some("fsharp", tab.Replace("C#", "F#"))
                    | "fsharp" -> Some("csharp", tab.Replace("F#", "C#"))
                    | _ -> None

                match partner with
                | Some partner when tab = snd partner || not (List.contains partner tabs) ->
                    failwith $"Docs/{file} has a {language} sample without its {fst partner} version: tab=\"{tab}\""
                | _ -> ()

        let shown = HashSet<Block>()

        let code (block: CodeBlock) =
            match block with
            | :? FencedCodeBlock as fence when shown.Contains fence -> ""
            | :? FencedCodeBlock as fence ->
                let draw (item: FencedCodeBlock) =
                    Code.block
                        (if isNull item.Info then "text" else item.Info)
                        (option "title" item)
                        (item.Lines.ToString())

                // A name that comes round again belongs to the next sample.
                let seen = HashSet<string> [ "" ]

                let rest =
                    Seq.initInfinite (fun step -> fence.Parent.IndexOf(fence) + step)
                    |> Seq.takeWhile (fun index ->
                        index < fence.Parent.Count
                        && match fence.Parent[index] with
                           | :? FencedCodeBlock as next -> seen.Add(option "tab" next)
                           | _ -> false)
                    |> Seq.map (fun index -> fence.Parent[index] :?> FencedCodeBlock)
                    |> List.ofSeq

                if rest.Length < 2 then
                    paired [ fence ]
                    draw fence
                else
                    paired rest

                    let tabs =
                        rest
                        |> List.map (fun item ->
                            shown.Add item |> ignore
                            let name = escape (option "tab" item)
                            $"<div class=\"tab\" data-tab=\"{name}\"><p class=\"tab-name\">{name}</p>{draw item}</div>")

                    $"<div class=\"tabs\">{fragments tabs}</div>\n"
            | _ -> Code.block "text" "" (block.Lines.ToString())

        let render (item: MarkdownObject) =
            use writer = new StringWriter()
            let renderer = HtmlRenderer writer
            pipeline.Setup renderer

            renderer.ObjectRenderers.ReplaceOrAdd<CodeBlockRenderer>(CodeRenderer code)
            |> ignore

            renderer.ObjectRenderers.ReplaceOrAdd<CodeInlineRenderer>(NameRenderer names)
            |> ignore

            renderer.ObjectRenderers.ReplaceOrAdd<HeadingRenderer>(SectionRenderer())
            |> ignore

            renderer.ObjectRenderers.ReplaceOrAdd<LinkInlineRenderer>(ImageRenderer folder)
            |> ignore

            renderer.Render item |> ignore
            writer.ToString()

        let description =
            match document |> Seq.tryHead with
            | Some(:? ParagraphBlock as opening) ->
                opening.GetAttributes().AddClass "lede"
                blockText opening
            | _ -> failwith $"Docs/{file} must open with a plain paragraph after its title."

        let headings =
            document
            |> Seq.choose (function
                | :? HeadingBlock as heading when heading.Level < 4 ->
                    Some
                        {
                            Level = heading.Level
                            Id = heading.GetAttributes().Id
                            Title = blockText heading
                        }
                | _ -> None)
            |> List.ofSeq

        let sections =
            let parts = List<string * string * StringBuilder>()
            parts.Add("", "", StringBuilder())

            for block in document do
                match block with
                | :? HeadingBlock as heading ->
                    parts.Add(heading.GetAttributes().Id, blockText heading, StringBuilder())
                | _ ->
                    let _, _, text = parts[parts.Count - 1]
                    text.Append(blockText block).Append(' ') |> ignore

            parts
            |> Seq.map (fun (id, heading, text) -> id, heading, Regex.Replace(text.ToString(), @"\s+", " ").Trim())
            |> List.ofSeq

        {
            Path = Path.ChangeExtension(file, ".html")
            Title = title
            Description = description
            Body = render document
            Headings = headings
            Source = file
            Wide = wide
            Sections = sections
        }

// ---------------------------------------------------------------------------
// The page around the content

type private NavItem = { Label: string; Url: string }
type private NavGroup = { Name: string; Items: NavItem list }

let private frame (version: string) (nav: NavGroup list) (page: Page) =
    let depth = page.Path.Split('/').Length
    let docs = String.replicate (depth - 1) "../"
    let site = docs + "../"
    let isApi = page.Path.StartsWith("api/", StringComparison.Ordinal)
    let current = if isApi then "api/index.html" else page.Path

    let side =
        nav
        |> List.map (fun group ->
            let links =
                group.Items
                |> List.map (fun item ->
                    let mark =
                        if item.Url = page.Path then " aria-current=\"page\""
                        elif item.Url = current then " aria-current=\"true\""
                        else ""

                    $"<li><a href=\"{docs}{item.Url}\"{mark}>{escape item.Label}</a></li>")

            $"<p>{escape group.Name}</p><ul>{fragments links}</ul>\n")
        |> fragments

    let contents =
        page.Headings
        |> List.map (fun h -> $"<li class=\"l{h.Level}\"><a href=\"#{h.Id}\">{breakable h.Title}</a></li>")
        |> fragments

    let hasContents = page.Headings.Length > 1

    let onward =
        let order = nav |> List.collect (fun group -> group.Items)

        match order |> List.tryFindIndex (fun item -> item.Url = page.Path) with
        | None -> ""
        | Some index ->
            let link position style (lead: string) =
                match List.tryItem position order with
                | Some item when position >= 0 ->
                    $"<a class=\"{style}\" href=\"{docs}{item.Url}\">{lead}{escape item.Label}</a>"
                | _ -> ""

            $"""<nav class="onward" aria-label="More pages">{link (index + 1) "pennant" "Next: "}{link (index - 1) "plain" "Back to "}</nav>"""

    let edit =
        if isNull page.Source then
            ""
        else
            $"<p class=\"edit\"><a href=\"{repository}/edit/main/Docs/{page.Source}\">Edit this page on GitHub</a></p>"

    let crumb =
        if isApi && page.Path <> "api/index.html" then
            "<p class=\"crumb\"><a href=\"index.html\">API reference</a></p>"
        else
            ""

    let group =
        nav
        |> List.tryFind (fun group -> group.Items |> List.exists (fun item -> item.Url = current))
        |> Option.map (fun group -> group.Name)
        |> Option.defaultValue "Docs"

    let siteLinks =
        [
            "overview.html", "Overview"
            "sessions.html", "Sessions"
            "durability.html", "Durability"
            "build.html", "Build"
        ]
        |> List.map (fun (url, label) -> $"<a href=\"{site}{url}\">{label}</a>")
        |> fragments

    let docsLink = $"<a href=\"{docs}index.html\" aria-current=\"true\">Docs</a>"

    let toc =
        if hasContents then
            $"<nav class=\"toc\" aria-label=\"On this page\"><p>On this page</p><ul>{contents}</ul></nav>"
        else
            "<div class=\"toc\"></div>"

    let tocSmall =
        if hasContents then
            $"<details class=\"toc-small\"><summary>On this page</summary><ul>{contents}</ul></details>"
        else
            ""

    // On small screens the contents follow the introduction.
    let content =
        let index = page.Body.IndexOf("</p>", StringComparison.Ordinal)

        if index < 0 then
            page.Body
        else
            page.Body.Insert(index + 4, "\n" + tocSmall)

    let kind =
        [
            if page.Wide then
                "wide"
            if isApi then
                "api"
            if page.Path = "index.html" then
                "front"
        ]
        |> String.concat " "

    let search =
        "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2.2\" stroke-linecap=\"round\" aria-hidden=\"true\"><circle cx=\"10.5\" cy=\"10.5\" r=\"6.5\"/><path d=\"m15.5 15.5 5 5\"/></svg>"

    let language =
        if content.Contains "data-tab=\"C#\"" || content.Contains ", C#\"" then
            "<div class=\"language\" role=\"group\" aria-label=\"Language of the samples\"><button type=\"button\" aria-pressed=\"true\">C#</button><button type=\"button\" aria-pressed=\"false\">F#</button></div>"
        else
            ""

    $"""<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>{escape page.Title} | Legate docs</title>
<meta name="description" content="{escape page.Description}">
<meta name="theme-color" content="#0a0d14" media="(prefers-color-scheme: dark)">
<meta name="theme-color" content="#f3f5f9" media="(prefers-color-scheme: light)">
<script>try{{const t=localStorage.getItem('legate-theme');if(t==='light'||t==='dark')document.documentElement.dataset.theme=t}}catch(_){{}}</script>
<link rel="icon" type="image/svg+xml" sizes="any" href="{site}logo/favicon.svg">
<link rel="preload" href="{site}fonts/exo2-latin.woff2" as="font" type="font/woff2" crossorigin>
<link href="https://fonts.googleapis.com/css2?family=JetBrains+Mono:wght@400;500;600&display=swap" rel="stylesheet">
<link rel="stylesheet" href="{site}site.css?v={version}">
<link rel="stylesheet" href="{site}docs.css?v={version}">
</head>
<body data-docs="{docs}" data-version="{version}">
<svg width="0" height="0" style="position:absolute" aria-hidden="true">
  <symbol id="standard" viewBox="8 5 18 23"><path class="mast" d="M9 6h3v21H9Z"/><path class="cloth" d="M12 7H25L23.4 9.4H12ZM12 10.2H22.87L21.27 12.6H12ZM12 13.4H21.27L22.87 15.8H12ZM12 16.6H23.4L25 19H12Z"/></symbol>
</svg>
<a class="skip" href="#main">Skip to content</a>

<header class="top">
  <a class="brand" href="{site}index.html" aria-label="Legate home"><svg width="26" height="33" aria-hidden="true"><use href="#standard"/></svg>Legate</a>
  <nav class="top-links" aria-label="Main navigation">{siteLinks}{docsLink}</nav>
  <button class="find" type="button" hidden>{search}<span>Search</span><kbd>/</kbd></button>
  {language}
  <button class="theme-btn" type="button" aria-label="Switch color theme"></button>
  <a class="top-github" href="{repository}">GitHub</a>
  <details class="menu">
    <summary>Menu</summary>
    <nav aria-label="Mobile navigation">{siteLinks}{docsLink}<a href="{repository}">GitHub</a></nav>
  </details>
</header>

<div class="docbar">
  <button type="button" popovertarget="side"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" aria-hidden="true"><path d="M4 7h16M4 12h16M4 17h10"/></svg><span>{escape group}</span></button>
  <button class="find" type="button" aria-label="Search" hidden>{search}</button>
</div>

<div class="docs {kind}">
<nav class="side" id="side" popover aria-label="Documentation">
{side}</nav>
<main id="main">
<article class="doc">
{crumb}<h1>{escape page.Title}</h1>
{content}
{edit}
{onward}
</article>
</main>
{toc}
</div>

<footer>
  <span>A <a href="https://kubebridge.com">Kubebridge</a> project</span>
  <nav aria-label="Footer">
    <a href="{docs}index.html">Docs</a>
    <a href="{repository}">GitHub</a>
    <a href="https://www.nuget.org/packages/Legate">NuGet</a>
  </nav>
</footer>
<script src="{site}theme.js?v={version}"></script>
<script src="{site}tabs.js?v={version}"></script>
<script src="{site}docs.js?v={version}"></script>
</body>
</html>
"""

let private redirect (path: string) (target: string) =
    let link =
        if path.StartsWith("api/", StringComparison.Ordinal) then
            "../" + target
        else
            target

    $"""<!DOCTYPE html>
<html lang="en"><head><meta charset="utf-8"><title>Moved | Legate docs</title>
<link rel="canonical" href="{siteUrl}docs/{target}"><meta http-equiv="refresh" content="0; url={link}"></head>
<body><p>This page moved to <a href="{link}">{target}</a>.</p></body></html>
"""

// ---------------------------------------------------------------------------
// Every link inside the finished site must reach a file, and every anchor an id.

let private checkLinks (output: string) =
    let origin = Uri siteUrl
    let ids = Dictionary<string, HashSet<string>>()

    let idsOf file =
        match ids.TryGetValue file with
        | true, found -> found
        | _ ->
            let found =
                Regex.Matches(File.ReadAllText file, "\\sid=\"([^\"]+)\"")
                |> Seq.map (fun hit -> hit.Groups[1].Value)
                |> HashSet

            ids[file] <- found
            found

    let broken = List<string>()
    let mutable count = 0

    for file in Directory.GetFiles(output, "*.html", SearchOption.AllDirectories) do
        let page = Uri(origin, Path.GetRelativePath(output, file).Replace('\\', '/'))

        for hit in Regex.Matches(File.ReadAllText file, "\\s(?:href|src)=\"([^\"]*)\"") do
            let link = WebUtility.HtmlDecode hit.Groups[1].Value
            let target = Uri(page, link)

            if target.Host = origin.Host then
                count <- count + 1

                let local =
                    Path.Combine(output, Uri.UnescapeDataString(target.AbsolutePath.TrimStart '/'))

                let local =
                    if Directory.Exists local then
                        Path.Combine(local, "index.html")
                    else
                        local

                let anchor = Uri.UnescapeDataString(target.Fragment.TrimStart '#')

                let sound =
                    File.Exists local
                    && (anchor = ""
                        || not (local.EndsWith(".html", StringComparison.Ordinal))
                        || (idsOf local).Contains anchor)

                if not sound then
                    broken.Add $"{page.AbsolutePath} -> {link}"

    if broken.Count > 0 then
        failwith $"""{broken.Count} broken links:{"\n"}{String.Join("\n", Seq.distinct broken)}"""

    count

/// Packs the agent bundle that the specification offers as a template.
let private writeTemplate (root: string) (path: string) =
    let folder = Path.Combine(root, "samples", "agent-bundle")
    use archive = ZipFile.Open(path, ZipArchiveMode.Create)

    for file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories) |> Array.sort do
        let entry =
            archive.CreateEntry(Path.GetRelativePath(folder, file).Replace('\\', '/'))

        // The same files give the same archive in every build.
        entry.LastWriteTime <- DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
        use content = entry.Open()
        content.Write(File.ReadAllBytes file)

let build (root: string) =
    let output = Path.Combine(root, "artifacts", "pages")
    let site = Path.Combine(root, "site")
    let docs = Path.Combine(output, "docs")

    if Directory.Exists(Path.Combine(site, "docs")) then
        failwith "site/docs would hide the documentation."

    use nav =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "Docs", "nav.json")))

    let listed =
        [
            for group in nav.RootElement.GetProperty("groups").EnumerateArray() do
                group.GetProperty("title").GetString(),
                [
                    for page in group.GetProperty("pages").EnumerateArray() do
                        if page.ValueKind = JsonValueKind.String then
                            page.GetString(), null
                        else
                            page.GetProperty("file").GetString(), page.GetProperty("label").GetString()
                ]
        ]

    let files = listed |> List.collect snd |> List.map fst
    let published = HashSet<string> files

    if published.Count <> files.Length then
        failwith "Docs/nav.json lists a page twice."

    use api = new Api.Reference(root)

    let guides =
        files
        |> List.map (fun file -> file, Guide.read root published api.Names file)
        |> Map.ofList

    let groups =
        listed
        |> List.mapi (fun index (title, pages) ->
            let items =
                pages
                |> List.map (fun (file, label) ->
                    {
                        Label = if isNull label then guides[file].Title else label
                        Url = guides[file].Path
                    })

            let last = index = listed.Length - 1

            {
                Name = title
                Items =
                    if last then
                        items
                        @ [
                            {
                                Label = "API reference"
                                Url = "api/index.html"
                            }
                        ]
                    else
                        items
            })

    if Directory.Exists output then
        Directory.Delete(output, true)

    for file in Directory.GetFiles(site, "*", SearchOption.AllDirectories) do
        let target = Path.Combine(output, Path.GetRelativePath(site, file))
        Directory.CreateDirectory(Path.GetDirectoryName target) |> ignore
        File.Copy(file, target)

    // Browsers keep files for hours, so a changed stylesheet, script or search index needs a new address.
    let fingerprint (text: string) =
        let hash = Encoding.UTF8.GetBytes text |> Security.Cryptography.SHA256.HashData
        (Convert.ToHexStringLower hash).Substring(0, 8)

    for page in Directory.GetFiles(output, "*.html") do
        let html =
            Regex.Replace(
                File.ReadAllText page,
                "(?<=(?:href|src)=\")[\\w-]+\\.(?:css|js)(?=\")",
                fun file -> $"{file.Value}?v={fingerprint (File.ReadAllText(Path.Combine(site, file.Value)))}"
            )

        File.WriteAllText(page, html)

    let pages = (files |> List.map (fun file -> guides[file])) @ api.Pages()

    let search =
        [|
            for page in pages do
                for id, heading, text in page.Sections do
                    [|
                        (if id = "" then page.Path else $"{page.Path}#{id}")
                        page.Title
                        heading
                        text
                    |]
        |]
        |> JsonSerializer.Serialize

    let version =
        [
            "site.css"
            "docs.css"
            "docs.js"
            "tabs.js"
            "theme.js"
        ]
        |> List.map (fun name -> File.ReadAllText(Path.Combine(site, name)))
        |> fun assets -> fingerprint (String.Join("", search :: assets))

    Directory.CreateDirectory(Path.Combine(docs, "api")) |> ignore

    let write (path: string) (text: string) =
        File.WriteAllText(Path.Combine(docs, path), text.ReplaceLineEndings "\n")

    for page in pages do
        write page.Path (frame version groups page)

    match nav.RootElement.TryGetProperty "moved" with
    | true, moved ->
        for item in moved.EnumerateObject() do
            if File.Exists(Path.Combine(docs, item.Name)) then
                failwith $"Docs/nav.json moves a page that still exists: {item.Name}"

            write item.Name (redirect item.Name (item.Value.GetString()))
    | _ -> ()

    // The earlier docs had a page for each namespace, such as api/Legate.Storage.html.
    let packages =
        (pages |> List.find (fun page -> page.Path = "api/index.html")).Headings
        |> List.map (fun heading -> heading.Title, "#" + heading.Id)
        |> Map.ofList

    let namespaces =
        packages.Keys
        |> Seq.collect (fun name ->
            let parts = name.Split '.'

            [
                for length in 1 .. parts.Length -> String.Join(".", Array.take length parts)
            ])
        |> Seq.distinct

    for name in namespaces do
        let path = $"api/{name}.html"
        let anchor = packages.TryFind name |> Option.defaultValue ""

        if not (File.Exists(Path.Combine(docs, path))) then
            write path (redirect path ("api/index.html" + anchor))

    write "search.json" search
    writeTemplate root (Path.Combine(docs, "agent-bundle.zip"))
    let links = checkLinks output

    printfn
        "Site ready: %d guides, %d API pages, %d links checked: %s"
        files.Length
        (pages.Length - files.Length)
        links
        output
