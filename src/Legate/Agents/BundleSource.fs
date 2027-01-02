// SPDX-License-Identifier: Apache-2.0
namespace Legate.Agents

open System
open System.Collections.Generic
open System.IO
open System.IO.Compression
open Legate

// Where the files of an agent bundle come from: a folder, or a zip file with
// the same layout. Everything that reads a bundle goes through IBundleSource,
// so both follow the same rules.

/// The two forms of a bundle.
type internal BundleFormat =
    | Folder
    | Zip

/// The files of one bundle. Paths start at the bundle and use '/', and "" is
/// the bundle itself.
type internal IBundleSource =

    abstract Format: BundleFormat

    /// The full path of the folder or the zip file.
    abstract Location: string

    /// The path that errors show for a file or a folder.
    abstract Describe: path: string -> string

    /// The names of the files directly in a folder, in ordinal order.
    abstract FilesIn: folder: string -> string list

    /// The names of the folders directly in a folder, in ordinal order.
    abstract FoldersIn: folder: string -> string list

    /// When a file was last changed.
    abstract ModifiedAt: path: string -> DateTimeOffset

    /// Opens a file of the agent, or returns null when there is none.
    abstract Open: path: string -> Stream | null

module internal BundleSource =

    /// The most that the files of one zip file may take up in memory.
    [<Literal>]
    let MaxUnpackedBytes = 33554432L

    let private fail (problem: string) : 'T = raise (ExecutionSetupException problem)

    /// Joins a folder of the bundle and a name in it.
    let combine (folder: string) (name: string) : string =
        if folder = "" then name else $"{folder}/{name}"

    /// Lists every file below a folder of the bundle.
    let rec allFiles (source: IBundleSource) (folder: string) : string list =
        [
            for name in source.FilesIn folder do
                yield combine folder name

            for name in source.FoldersIn folder do
                yield! allFiles source (combine folder name)
        ]

    /// Runs work that reads a bundle, and explains why it could not be read.
    /// <param name="location">The folder or the zip file.</param>
    /// <param name="work">The work to run.</param>
    /// <exception cref="T:Legate.ExecutionSetupException">The bundle could not be read.</exception>
    let reading (location: string) (work: unit -> 'T) : 'T =
        try
            work ()
        with
        | :? InvalidDataException as error ->
            fail $"The agent bundle '{location}' is not a valid zip file: {error.Message}"
        | :? IOException as error -> fail $"The agent bundle '{location}' could not be read: {error.Message}"
        | :? UnauthorizedAccessException as error ->
            fail $"The agent bundle '{location}' could not be read: {error.Message}"

    /// Opens a bundle in a folder. Its files are read from disk on every call.
    /// <param name="root">The full path of the folder.</param>
    let folder (root: string) : IBundleSource =
        let full (path: string) =
            if path = "" then
                root
            else
                Path.GetFullPath(Path.Combine(root, path))

        let namesIn (list: string -> string array) (folder: string) =
            let path = full folder

            if Directory.Exists path then
                list path
                |> Array.map (fun item -> string (Path.GetFileName item))
                |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
                |> Array.toList
            else
                []

        { new IBundleSource with
            member _.Format = Folder
            member _.Location = root
            member _.Describe path = full path
            member _.FilesIn folder = namesIn Directory.GetFiles folder
            member _.FoldersIn folder = namesIn Directory.GetDirectories folder

            member _.ModifiedAt path =
                DateTimeOffset(File.GetLastWriteTimeUtc(full path), TimeSpan.Zero)

            member _.Open path =
                let file = full path

                if File.Exists file then
                    new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)
                else
                    null
        }

    /// The segments of an entry's path. Some tools write '\' instead of '/'.
    let private segmentsOf (entry: ZipArchiveEntry) : string list =
        entry.FullName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
        |> Array.filter (fun segment -> segment <> ".")
        |> Array.toList

    /// The files that macOS adds to a zip file.
    let private isFromMacOs (segments: string list) =
        List.head segments = "__MACOSX" || List.last segments = ".DS_Store"

    /// Reads an entry into memory. The size in the zip file is only a claim,
    /// so the bytes are counted while they are unpacked.
    let private unpackEntry (location: string) (budget: int64) (entry: ZipArchiveEntry) : byte array =
        use content = entry.Open()
        use target = new MemoryStream()
        let buffer = Array.zeroCreate<byte> 81920
        let mutable count = content.Read(buffer, 0, buffer.Length)

        while count > 0 do
            if target.Length + int64 count > budget then
                fail
                    $"The agent bundle '{location}' unpacks to more than {MaxUnpackedBytes / 1048576L} MB. Remove the large files from its .agents folder."

            target.Write(buffer, 0, count)
            count <- content.Read(buffer, 0, buffer.Length)

        target.ToArray()

    /// Unpacks the files of the agent into memory.
    let private unpack (location: string) : IBundleSource =
        use file =
            new FileStream(location, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)

        use archive = new ZipArchive(file, ZipArchiveMode.Read)

        let entries =
            [
                for entry in archive.Entries do
                    let segments = segmentsOf entry

                    if not segments.IsEmpty && not (isFromMacOs segments) then
                        let isFolder = entry.FullName.EndsWith '/' || entry.FullName.EndsWith '\\'
                        segments, isFolder, entry
            ]

        // Most tools put the folder itself in the zip file when asked to
        // compress a folder, so the bundle can be one level down.
        let top =
            entries |> List.map (fun (segments, _, _) -> segments.Head) |> List.distinct

        let isTopFile =
            entries
            |> List.exists (fun (segments, isFolder, _) -> segments.Tail.IsEmpty && not isFolder)

        let inner =
            match top with
            | [ only ] when not isTopFile && not (only.StartsWith '.') -> Some only
            | _ -> None

        let files = Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal)
        let folders = HashSet<string>(StringComparer.Ordinal)

        for segments, isFolder, entry in entries do
            let segments = if inner.IsSome then segments.Tail else segments

            if not segments.IsEmpty then
                let parents = if isFolder then segments.Length else segments.Length - 1

                for depth in 1..parents do
                    folders.Add(String.Join('/', List.take depth segments)) |> ignore

                if not isFolder then
                    files[String.Join('/', segments)] <- entry

        let modified = Dictionary<string, DateTimeOffset>(StringComparer.Ordinal)
        let contents = Dictionary<string, byte array>(StringComparer.Ordinal)
        let mutable budget = MaxUnpackedBytes

        // Only these are ever read, so other files take no memory.
        for pair in files do
            if
                pair.Key = "AGENTS.md"
                || pair.Key.StartsWith(".agents/", StringComparison.Ordinal)
            then
                let content = unpackEntry location budget pair.Value
                budget <- budget - content.LongLength
                contents[pair.Key] <- content
                modified[pair.Key] <- pair.Value.LastWriteTime

        let namesIn (paths: string seq) (folder: string) =
            let prefix = if folder = "" then "" else folder + "/"

            paths
            |> Seq.filter (fun path ->
                path.StartsWith(prefix, StringComparison.Ordinal)
                && path.IndexOf('/', prefix.Length) < 0)
            |> Seq.map (fun path -> path.Substring prefix.Length)
            |> Seq.sortWith (fun a b -> String.CompareOrdinal(a, b))
            |> Seq.toList

        let filePaths = Seq.toArray files.Keys
        let folderPaths = Seq.toArray folders

        { new IBundleSource with
            member _.Format = Zip
            member _.Location = location

            member _.Describe path =
                Path.Combine(location, Option.defaultValue "" inner, path.Replace('/', Path.DirectorySeparatorChar))

            member _.FilesIn folder = namesIn filePaths folder
            member _.FoldersIn folder = namesIn folderPaths folder
            member _.ModifiedAt path = modified[path]

            member _.Open path =
                match contents.TryGetValue path with
                | true, content -> new MemoryStream(content, false)
                | _ -> null
        }

    /// Opens the bundle at a path, which can be a folder or a zip file. Each
    /// call of the result returns the bundle as it is now. A zip file is
    /// unpacked again only after it has changed.
    /// <param name="location">The full path of the folder or the zip file.</param>
    let at (location: string) : unit -> IBundleSource =
        let unpacked = ref None

        fun () ->
            reading location (fun () ->
                let file = FileInfo location

                if Directory.Exists location then
                    folder location
                elif file.Exists then
                    let version = file.LastWriteTimeUtc, file.Length

                    match unpacked.Value with
                    | Some(known, source) when known = version -> source
                    | _ ->
                        let source = unpack location
                        unpacked.Value <- Some(version, source)
                        source
                else
                    fail $"The agent bundle '{location}' does not exist.")
