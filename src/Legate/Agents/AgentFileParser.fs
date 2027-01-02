// SPDX-License-Identifier: Apache-2.0
module internal Legate.Agents.AgentFileParser

open System
open System.Collections.Generic
open System.IO
open Legate
open YamlDotNet.Core
open YamlDotNet.RepresentationModel

// Reads the Markdown files of an agent bundle: YAML frontmatter between two
// `---` lines, then the instructions. Docs/agent-bundle-spec.md describes the
// format. Every problem raises an ExecutionSetupException that names the file
// and says what to write, because its message is the startup error.

/// The model reference of an agent that names no model. The runtime then uses
/// the default model, or the calling agent's model for a sub-agent.
let internal defaultModel: ModelReference = ModelReference.Parse "legate/default"

/// What an <c>AGENTS.md</c> or <c>AGENT.md</c> file defines.
type internal AgentFileDefinition =
    {
        /// The agent's name.
        Name: string
        /// What the agent is for, or null.
        Description: string | null
        /// The model the agent runs on, or <c>defaultModel</c>.
        Model: ModelReference
        /// The tools the agent may use, or None for all of them.
        Tools: string list option
        /// The text below the frontmatter.
        SystemPrompt: string
    }

/// Stops the load because of a problem in one file.
/// <param name="path">The file with the problem.</param>
/// <param name="problem">The rest of the sentence that starts with the file.</param>
let fail (path: string) (problem: string) : 'T =
    raise (ExecutionSetupException $"The agent bundle file '{path}' {problem}")

/// Reads one file of a bundle as text, with line feeds as line breaks.
/// <param name="path">The file, as errors name it.</param>
/// <param name="content">The content of the file.</param>
/// <returns>The text.</returns>
let readText (path: string) (content: Stream) : string =
    if content.Length > int64 SkillDiscovery.MaxSkillFileBytes then
        fail path $"is larger than {SkillDiscovery.MaxSkillFileBytes / 1024} KB. Move the details to a skill."

    use reader = new StreamReader(content)
    reader.ReadToEnd().Replace("\r\n", "\n")

/// Splits a file into its frontmatter and the text below it.
let private split (path: string) (text: string) : string * string =
    let lines = text.Split '\n'
    let isMarker (line: string) = line.TrimEnd() = "---"

    if not (isMarker lines[0]) then
        fail path "must start with a '---' line, followed by its frontmatter and another '---' line."

    match Array.FindIndex(lines, 1, isMarker) with
    | -1 -> fail path "has no '---' line that ends its frontmatter."
    | closing -> String.Join('\n', lines[1 .. closing - 1]), String.Join('\n', lines[closing + 1 ..]).Trim()

/// Parses the frontmatter into its fields.
let private fieldsOf (path: string) (yaml: string) : Dictionary<string, YamlNode> =
    let stream = YamlStream()

    try
        use reader = new StringReader(yaml)
        stream.Load reader
    with :? YamlException as error ->
        // The opening marker is line 1 of the file.
        let line = error.Start.Line + 1L

        fail
            path
            $"has invalid YAML near line {line}: {error.Message} A value that contains ': ' or starts with a symbol needs quotes."

    let fields = Dictionary<string, YamlNode>(StringComparer.Ordinal)

    if stream.Documents.Count > 0 then
        match stream.Documents[0].RootNode with
        | :? YamlMappingNode as mapping ->
            for pair in mapping.Children do
                match pair.Key with
                | :? YamlScalarNode as key when not (isNull (box key.Value)) -> fields[string key.Value] <- pair.Value
                | _ -> ()
        | _ -> fail path "needs frontmatter with one 'key: value' on each line."

    fields

/// Reads a text field. A field that is absent or blank reads as None.
let private textField (path: string) (fields: Dictionary<string, YamlNode>) (key: string) : string option =
    match fields.TryGetValue key with
    | false, _ -> None
    | true, (:? YamlScalarNode as scalar) ->
        Option.ofObj scalar.Value
        |> Option.map (fun value -> value.Trim())
        |> Option.filter (fun value -> value <> "")
    | _ -> fail path $"has a '{key}' that is not plain text."

/// Reads the model field. An absent field reads as the default model.
let private modelField (path: string) (fields: Dictionary<string, YamlNode>) : ModelReference =
    match textField path fields "model" with
    | None -> defaultModel
    | Some raw ->
        let mutable model = defaultModel

        if ModelReference.TryParse(raw, &model) then
            model
        else
            fail path $"has the model '{raw}'. Write it as provider/model, for example 'openai/{raw}'."

/// Reads the tools field. An absent field reads as None.
let private toolsField (path: string) (fields: Dictionary<string, YamlNode>) : string list option =
    let notAList () =
        fail path "has 'tools' that are not a list of names. Write each name on its own line, after '- '."

    match fields.TryGetValue "tools" with
    | false, _ -> None
    | true, (:? YamlSequenceNode as items) ->
        items.Children
        |> Seq.map (fun item ->
            match item with
            | :? YamlScalarNode as name when not (String.IsNullOrWhiteSpace name.Value) -> (string name.Value).Trim()
            | _ -> notAList ())
        |> Seq.toList
        |> Some
    | _ -> notAList ()

/// Reads a bundle's <c>AGENTS.md</c>.
/// <param name="path">The file, as errors name it.</param>
/// <param name="text">The text of the file.</param>
/// <returns>The bundle's agent.</returns>
let parseAgent (path: string) (text: string) : AgentFileDefinition =
    let yaml, body = split path text
    let fields = fieldsOf path yaml

    // The session's own agent always gets every tool, so a list here would
    // promise a restriction that does not exist.
    if fields.ContainsKey "tools" then
        fail path "has 'tools', which only works in the AGENT.md of a sub-agent. Remove it."

    {
        Name =
            textField path fields "name"
            |> Option.defaultWith (fun () ->
                fail path "has no 'name'. Add it to the frontmatter, for example 'name: support'.")
        Description = textField path fields "description" |> Option.toObj
        Model = modelField path fields
        Tools = None
        SystemPrompt = body
    }

/// Reads the <c>AGENT.md</c> of a sub-agent.
/// <param name="name">The name of the sub-agent's folder.</param>
/// <param name="path">The file, as errors name it.</param>
/// <param name="text">The text of the file.</param>
/// <returns>The sub-agent.</returns>
let parseSubAgent (name: string) (path: string) (text: string) : AgentFileDefinition =
    let yaml, body = split path text
    let fields = fieldsOf path yaml

    match textField path fields "name" with
    | Some other when other <> name ->
        fail path $"has the name '{other}', but its folder is '{name}'. Use the same name or remove it from the file."
    | _ -> ()

    {
        Name = name
        Description =
            textField path fields "description"
            |> Option.defaultWith (fun () ->
                fail path "has no 'description'. The calling agent needs it to know when to use this sub-agent.")
        Model = modelField path fields
        Tools = toolsField path fields
        SystemPrompt = body
    }

/// Reads the <c>SKILL.md</c> of a skill.
/// <param name="name">The name of the skill's folder.</param>
/// <param name="path">The file, as errors name it.</param>
/// <param name="text">The text of the file.</param>
/// <returns>The skill.</returns>
let parseSkill (name: string) (path: string) (text: string) : SkillDiscovery.SkillSummary =
    match SkillDiscovery.parseSkillDocument text with
    | Error reason -> fail path $"is not a valid skill: {reason}."
    | Ok skill when skill.Name <> name ->
        fail path $"has the name '{skill.Name}', but its folder is '{name}'. Use the same name for both."
    | Ok skill when String.IsNullOrWhiteSpace skill.Description ->
        fail path "has no 'description'. The agent needs it to know when to load this skill."
    | Ok skill -> skill
