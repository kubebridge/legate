// SPDX-License-Identifier: Apache-2.0
namespace Legate.Agents

open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.RegularExpressions
open System.Threading.Tasks
open Legate
open Microsoft.Extensions.Logging

// Agent bundles: one folder or zip file per agent, with an AGENTS.md, skills
// and sub-agents. Docs/agent-bundle-spec.md is the specification and this file
// implements it, so change them together.

/// The files of one bundle, in the form the skill tool reads packages. A
/// bundle has one version and cannot be written to.
[<Sealed>]
type internal BundleFiles(source: IBundleSource, skills: string list) =

    static let readOnly () =
        NotSupportedException "An agent bundle is read-only."

    /// The version the files are read under.
    static member Version = "bundle"

    interface IAgentPackageStore with

        member _.GetPackageInfo(_, _, _) =
            Task.FromResult<AgentPackageInfo | null>(
                AgentPackageInfo(null, ResizeArray<string>(skills), ResizeArray<string>(), null, BundleFiles.Version)
            )

        member _.ReadFile(_, _, _, path, _) =
            Task.FromResult(source.Open(AgentPackagePaths.Normalise path))

        member _.ListFiles(_, _, _, prefix, _) =
            let files =
                AgentPackagePaths.Normalise prefix
                |> BundleSource.allFiles source
                |> List.toArray

            Array.Sort(files, StringComparer.Ordinal)
            Task.FromResult(files :> IReadOnlyList<string>)

        member _.ListVersions(_, _, _) =
            Task.FromResult(ResizeArray<AgentPackageVersion>() :> IReadOnlyList<AgentPackageVersion>)

        member _.UploadPackage(_, _, _, _, _, _) =
            Task.FromException<AgentPackageVersion>(readOnly ())

        member _.ReplacePackageVersion(_, _, _, _, _, _) =
            Task.FromException<AgentPackageVersion>(readOnly ())

        member _.DeletePackageVersion(_, _, _, _) = Task.FromException<bool>(readOnly ())

/// One loaded bundle.
type internal AgentBundle =
    {
        /// The folder or zip file the bundle was read from.
        Source: IBundleSource
        /// The agent that <c>AGENTS.md</c> defines.
        Agent: Agent
        /// The agent's skills, in name order.
        Skills: SkillDiscovery.SkillSummary list
        /// The agent's sub-agents, in name order. No other agent sees them.
        SubAgents: Agent list
        /// The files the skill tool reads.
        Files: IAgentPackageStore
    }

/// Reads bundles.
module internal AgentBundles =

    /// The page that describes the format, named in startup errors.
    [<Literal>]
    let SpecUrl = "https://legate.kubebridge.com/docs/agent-bundle-spec.html"

    [<Literal>]
    let private MaxNameLength = 64

    let private namePattern =
        Regex(@"\A[a-z0-9]+(-[a-z0-9]+)*\z", RegexOptions.CultureInvariant)

    let private fail (problem: string) : 'T = raise (ExecutionSetupException problem)

    /// The ID of an agent that comes from a file: the same name always gives
    /// the same ID, on every start and every machine.
    /// <param name="scope">What the name is unique in.</param>
    /// <param name="name">The agent's name.</param>
    /// <returns>The agent's ID.</returns>
    let idOf (scope: string) (name: string) : AgentId =
        let hash = SHA256.HashData(Encoding.UTF8.GetBytes(scope + "\n" + name))
        AgentId.Parse(Ulid(ReadOnlySpan<byte>(hash, 0, 16)).ToString())

    /// The ID of an agent that the host adds from a folder or in code without
    /// setting one. Both use the same rule, so an agent keeps its sessions when
    /// it moves from code to a folder.
    /// <param name="name">The agent's name.</param>
    /// <returns>The agent's ID.</returns>
    let agentIdOf (name: string) : AgentId = idOf "legate/agent" name

    /// Finds a file by its exact name, also where the file system ignores
    /// case, so that a bundle that loads on one machine loads on all.
    let private findFile (source: IBundleSource) (folder: string) (name: string) : string option =
        let names = source.FilesIn folder

        if List.contains name names then
            Some(BundleSource.combine folder name)
        else
            match
                names
                |> List.tryFind (fun other -> String.Equals(other, name, StringComparison.OrdinalIgnoreCase))
            with
            | Some other ->
                let path = source.Describe(BundleSource.combine folder other)
                fail $"Rename '{path}' to '{name}': the case of the name matters."
            | None -> None

    /// Lists the folders below one of the bundle's folders, each with the
    /// file that defines it.
    let private definitions (source: IBundleSource) (parent: string) (fileName: string) : (string * string) list =
        [
            for name in source.FoldersIn parent do
                let folder = BundleSource.combine parent name

                if name.Length > MaxNameLength || not (namePattern.IsMatch name) then
                    fail
                        $"Rename the folder '{source.Describe folder}'. Its name can have up to {MaxNameLength} lowercase letters, digits and single hyphens, for example 'refund-policy'."

                match findFile source folder fileName with
                | Some file -> name, file
                | None -> fail $"The folder '{source.Describe folder}' has no {fileName}."
        ]

    /// Explains why a folder or a zip file is not a bundle.
    let private missingAgentsFile (source: IBundleSource) : 'T =
        let child =
            source.FoldersIn ""
            |> List.tryFind (fun folder -> source.FilesIn folder |> List.contains "AGENTS.md")

        let oldFile =
            source.FilesIn ""
            |> List.tryFind (fun file -> file.EndsWith(".md", StringComparison.OrdinalIgnoreCase))

        match source.Format, child, oldFile with
        | Folder, Some child, _ ->
            fail
                $"The folder '{source.Location}' has no AGENTS.md, but the folder '{child}' in it does. Call AddFromBundle once for each agent, with the folder that holds its AGENTS.md."
        | Folder, None, Some file ->
            fail
                $"The folder '{source.Location}' has no AGENTS.md. Legate no longer reads separate agent files such as '{file}'. Give each agent its own folder with an AGENTS.md: {SpecUrl}"
        | Folder, None, None ->
            fail $"The folder '{source.Location}' has no AGENTS.md, so it is not an agent bundle: {SpecUrl}"
        | Zip, Some child, _ ->
            fail
                $"The zip file '{source.Location}' has no AGENTS.md at its top, but the folder '{child}' in it does. Make one zip file for each agent, from the folder that holds its AGENTS.md."
        | Zip, None, _ ->
            fail $"The zip file '{source.Location}' has no AGENTS.md, so it is not an agent bundle: {SpecUrl}"

    let private toAgent
        (id: AgentId)
        (stamp: DateTimeOffset)
        (definition: AgentFileParser.AgentFileDefinition)
        : Agent =
        {
            Id = id
            Tenant = TenantId.Default
            Name = definition.Name
            Description = definition.Description
            Model = definition.Model
            SystemPrompt = definition.SystemPrompt
            EnvironmentVariables = null
            PermissionDefaults = null
            ToolSelection = SubAgents.toToolSelection definition.Tools
            PackageReference = null
            Enabled = true
            Schedule = null
            RowVersion = 0UL
            CreatedAt = stamp
            UpdatedAt = stamp
        }

    let private read (source: IBundleSource) (configure: Agent -> Agent) : AgentBundle =
        /// Parses a file under the name that errors show.
        let parse (parser: string -> string -> 'T) (path: string) : 'T =
            let shown = source.Describe path

            match source.Open path with
            | null -> fail $"The agent bundle file '{shown}' does not exist."
            | content -> parser shown (AgentFileParser.readText shown content)

        let agentsFile =
            findFile source "" "AGENTS.md"
            |> Option.defaultWith (fun () -> missingAgentsFile source)

        let definition = parse AgentFileParser.parseAgent agentsFile

        let agent =
            toAgent (agentIdOf definition.Name) (source.ModifiedAt agentsFile) definition
            |> configure

        let skills =
            definitions source ".agents/skills" "SKILL.md"
            |> List.map (fun (name, file) -> parse (AgentFileParser.parseSkill name) file)

        let subAgents =
            definitions source ".agents/agents" "AGENT.md"
            |> List.map (fun (name, file) ->
                parse (AgentFileParser.parseSubAgent name) file
                |> toAgent (idOf $"legate/agent/{agent.Id}" name) (source.ModifiedAt file))

        {
            Source = source
            Agent = agent
            Skills = skills
            SubAgents = subAgents
            Files = BundleFiles(source, skills |> List.map (fun skill -> skill.Name))
        }

    /// Loads one bundle.
    /// <param name="source">The bundle's files.</param>
    /// <param name="configure">Applies the host's own settings to the agent.</param>
    /// <returns>The bundle.</returns>
    /// <exception cref="T:Legate.ExecutionSetupException">The bundle is not valid.</exception>
    let load (source: IBundleSource) (configure: Agent -> Agent) : AgentBundle =
        BundleSource.reading source.Location (fun () -> read source configure)

    /// Lists the folders that look like part of the bundle and are not read.
    /// <param name="source">The bundle's files.</param>
    /// <returns>The folders, relative to the bundle.</returns>
    let ignoredFolders (source: IBundleSource) : string list =
        [
            "skills", "/SKILL.md"
            "agents", "/AGENT.md"
            ".agent", ".md"
        ]
        |> List.filter (fun (folder, ending) ->
            BundleSource.allFiles source folder
            |> List.exists (fun path -> path.EndsWith(ending, StringComparison.OrdinalIgnoreCase)))
        |> List.map fst

    /// The list of skills the model chooses from, or null without skills.
    /// <param name="bundle">The bundle, or None for an agent without one.</param>
    /// <returns>The text for the system prompt.</returns>
    let skillsText (bundle: AgentBundle option) : string | null =
        match bundle with
        | Some own when not own.Skills.IsEmpty ->
            "Before you start a task that one of these skills covers, load the skill with the skill tool.\n"
            + SkillDiscovery.buildAvailableSkillsBlock own.Skills
        | _ -> null

/// One bundle the host registered.
/// <param name="path">The bundle's folder or zip file, as the host wrote it.</param>
/// <param name="configure">Applies the host's own settings to the agent.</param>
[<Sealed>]
type internal AgentBundleRegistration(path: string, configure: Agent -> Agent) =

    member _.Path = path
    member _.Configure = configure

/// A registered bundle that is read from disk each time it is used. Once it has
/// loaded, a later mistake in its files is logged and the last good version
/// stays in use, so that an edit never stops a running application.
[<Sealed>]
type internal LiveAgentBundle(openSource: unit -> IBundleSource, configure: Agent -> Agent, logger: ILogger) =

    let gate = obj ()
    let mutable current: AgentBundle option = None
    let mutable reported = ""

    // Sessions refer to the ID, so it stays the same when the name changes.
    let configureKeepingId (agent: Agent) =
        let configured = configure agent

        match current with
        | Some loaded -> { configured with Id = loaded.Agent.Id }
        | None -> configured

    /// The bundle as it is on disk now, or the last version that loaded.
    member _.Read() : AgentBundle =
        lock gate (fun () ->
            match current with
            | None ->
                let loaded = AgentBundles.load (openSource ()) configureKeepingId
                current <- Some loaded
                loaded
            | Some last ->
                try
                    let loaded = AgentBundles.load (openSource ()) configureKeepingId
                    current <- Some loaded
                    reported <- ""
                    loaded
                with :? ExecutionSetupException as error ->
                    if error.Message <> reported then
                        reported <- error.Message

                        logger.LogError(
                            "{Problem} Legate keeps using the version of this agent that loaded before.",
                            error.Message
                        )

                    last)

/// Every bundle the host registered.
/// <param name="registrations">The registered bundles, in call order.</param>
/// <param name="replaced">The names of the agents from code, which replace a bundle with the same name.</param>
/// <param name="baseFolder">The folder that relative paths start from.</param>
/// <param name="logger">Reports problems that do not stop the application.</param>
[<Sealed>]
type internal AgentBundleCatalog
    (registrations: AgentBundleRegistration seq, replaced: string seq, baseFolder: string, logger: ILogger) =

    let replaced = Set.ofSeq replaced

    let bundles =
        registrations
        |> Seq.map (fun registration ->
            LiveAgentBundle(
                BundleSource.at (Path.GetFullPath(registration.Path, baseFolder)),
                registration.Configure,
                logger
            ))
        |> Seq.toList

    /// Reads every bundle, in call order.
    member _.Read() : AgentBundle list =
        bundles |> List.map (fun bundle -> bundle.Read())

    /// Finds the bundle of an agent. An agent from code can have the name and
    /// the ID of a bundle that it replaces, and gets nothing from it.
    /// <param name="id">The agent's ID.</param>
    /// <returns>The bundle, or None when the agent does not come from one.</returns>
    member this.Find(id: AgentId) : AgentBundle option =
        this.Read()
        |> List.tryFind (fun bundle -> bundle.Agent.Id.Equals id && not (replaced.Contains bundle.Agent.Name))

    /// Stops startup when a bundle is not valid.
    /// <exception cref="T:System.InvalidOperationException">A bundle is not valid, or two bundles define the same agent.</exception>
    member this.Validate() : unit =
        let loaded =
            try
                this.Read()
            with :? ExecutionSetupException as error ->
                invalidOp error.Message

        let rejectDuplicates (what: string) (key: AgentBundle -> string) =
            for value, same in loaded |> List.groupBy key do
                match same with
                | first :: second :: _ ->
                    invalidOp
                        $"The agent bundles '{first.Source.Location}' and '{second.Source.Location}' have the same {what} '{value}'. Give each agent its own."
                | _ -> ()

        rejectDuplicates "name" (fun bundle -> bundle.Agent.Name)
        rejectDuplicates "ID" (fun bundle -> string bundle.Agent.Id)

        for bundle in loaded do
            for folder in AgentBundles.ignoredFolders bundle.Source do
                logger.LogWarning(
                    "The folder {Folder} of the agent bundle {Root} is not used. Skills belong in .agents/skills and sub-agents in .agents/agents.",
                    folder,
                    bundle.Source.Location
                )
