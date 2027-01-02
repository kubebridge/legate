// SPDX-License-Identifier: Apache-2.0
namespace Legate.Llm

open System
open System.Collections.Generic
open System.Text.Json
open Anthropic.Models.Messages
open Legate
open Microsoft.Extensions.AI

/// Marks the parts of a request that Anthropic should cache. Anthropic
/// stores everything up to a mark, in the order tools, system prompt and
/// messages, and from each mark looks back at most 20 blocks for an entry
/// that it can read. The marks are set on copies, so they never reach the
/// session or the objects of the app.
module internal PromptCacheMarks =

    /// Anthropic refuses a request with more marks than this.
    [<Literal>]
    let MaxMarks = 4

    /// Where a content is: the index of its message, then its own.
    type private Position = (struct (int * int))

    /// The mark that the app put on a content, if any.
    let private appMark (content: AIContent) : CacheControlEphemeral option =
        let ofProperties (properties: AdditionalPropertiesDictionary | null) =
            match properties with
            | null -> None
            | properties ->
                properties.Values
                |> Seq.tryPick (function
                    | :? CacheControlEphemeral as mark -> Some mark
                    | _ -> None)

        match content.RawRepresentation with
        | :? ContentBlockParam as block -> Option.ofObj block.CacheControl
        | :? TextBlockParam as block -> Option.ofObj block.CacheControl
        | _ -> ofProperties content.AdditionalProperties

    /// True for a mark that keeps its entry for an hour.
    let private isLong (mark: CacheControlEphemeral) : bool =
        match mark.Ttl with
        | null -> false
        | lifetime -> lifetime.Value() = Ttl.Ttl1h

    /// How many of the tools the app marked.
    let private markedTools (options: ChatOptions | null) : int =
        let isMarked (tool: AITool) =
            match tool.GetService typeof<ToolUnion> with
            | :? ToolUnion as native -> not (isNull native.CacheControl)
            | _ ->
                tool.AdditionalProperties.Values
                |> Seq.exists (fun value -> value :? CacheControlEphemeral)

        match options with
        | null -> 0
        | options ->
            match options.Tools with
            | null -> 0
            | tools -> tools |> Seq.filter isMarked |> Seq.length

    let rec private containsMark (json: JsonElement) : bool =
        match json.ValueKind with
        | JsonValueKind.Object ->
            json.EnumerateObject()
            |> Seq.exists (fun property -> property.Name = "cache_control" || containsMark property.Value)
        | JsonValueKind.Array -> json.EnumerateArray() |> Seq.exists containsMark
        | _ -> false

    /// A marked copy of a content, or None when the adapter would drop the
    /// mark.
    let private tryMark (content: AIContent) : AIContent option =
        let mark (copy: AIContent) =
            Some(AIContentCacheExtensions.WithCacheControl(copy, CacheControlEphemeral()))

        match content.RawRepresentation, content with
        | (:? ContentBlockParam | :? TextBlockParam), _ -> None
        | _, (:? TextContent as text) when not (String.IsNullOrWhiteSpace text.Text) -> mark (TextContent text.Text)
        | _, (:? FunctionResultContent as result) ->
            mark (FunctionResultContent(result.CallId, result.Result, Exception = result.Exception))
        | _, (:? DataContent as data) when
            data.HasTopLevelMediaType "image"
            || data.HasTopLevelMediaType "text"
            || data.MediaType = "application/pdf"
            ->
            mark (DataContent(data.Data, data.MediaType))
        | _ -> None

    /// The messages that should end with a mark, the most useful one first.
    let private targets (messages: IReadOnlyList<ChatMessage>) : int list =
        let last = messages.Count - 1

        let lastBefore (index: int) (isMatch: ChatRole -> bool) =
            seq { index - 1 .. -1 .. 0 } |> Seq.tryFind (fun i -> isMatch messages[i].Role)

        // Where the previous model call ended. Its entry is read even when
        // the reply and its tool results are more than 20 blocks.
        let previousCall =
            lastBefore messages.Count (fun role -> role = ChatRole.Assistant)
            |> Option.bind (fun reply -> lastBefore reply (fun role -> role <> ChatRole.Assistant))

        // The system prompt and the tools before it, which other sessions
        // of the same agent share.
        let systemPrompt =
            match
                messages
                |> Seq.takeWhile (fun message -> message.Role = ChatRole.System)
                |> Seq.length
            with
            | 0 -> None
            | count -> Some(count - 1)

        // The next turn rebuilds this turn from the stored events, which
        // leave out the model's thinking. The prompt is the last place up to
        // which both are the same.
        let prompt = lastBefore last (fun role -> role = ChatRole.User)

        [
            Some last
            previousCall
            systemPrompt
            prompt
        ]
        |> List.choose id
        |> List.distinct

    /// Marks the messages of one request. Marks of the app stay as they are
    /// and count towards Anthropic's limit.
    let private markMessages (messages: IReadOnlyList<ChatMessage>) (options: ChatOptions | null) =
        let appMarks: (struct (Position * CacheControlEphemeral)) list =
            [
                for m in 0 .. messages.Count - 1 do
                    for c in 0 .. messages[m].Contents.Count - 1 do
                        match appMark messages[m].Contents[c] with
                        | Some mark -> struct (struct (m, c), mark)
                        | None -> ()
            ]

        // Anthropic refuses a mark for five minutes before one for an hour.
        let isAllowed (position: Position) =
            appMarks
            |> List.forall (fun struct (marked, mark) -> marked <> position && not (isLong mark && marked > position))

        // The last content of a message that carries a mark or can take one.
        let positionIn (m: int) =
            seq { messages[m].Contents.Count - 1 .. -1 .. 0 }
            |> Seq.tryFind (fun c ->
                let content = messages[m].Contents[c]
                (appMark content).IsSome || (tryMark content).IsSome)
            |> Option.map (fun c -> (struct (m, c): Position))

        let free = max 0 (MaxMarks - appMarks.Length - markedTools options)
        let result = ResizeArray<ChatMessage> messages

        for struct (m, c) in
            targets messages
            |> List.choose positionIn
            |> List.filter isAllowed
            |> List.truncate free do
            match tryMark messages[m].Contents[c] with
            | Some marked ->
                let message = messages[m].Clone()
                let contents = ResizeArray<AIContent> message.Contents
                contents[c] <- marked
                message.Contents <- contents
                result[m] <- message
            | None -> ()

        result :> IEnumerable<ChatMessage>

    /// Marks one request. Requests that nothing continues stay as they are,
    /// and so do requests whose raw parameters already carry marks.
    /// <param name="client">The client that the request goes to.</param>
    /// <param name="messages">The messages of the request.</param>
    /// <param name="options">The options of the request, or null.</param>
    /// <returns>The messages and options to send.</returns>
    let apply
        (client: IChatClient)
        (messages: IEnumerable<ChatMessage>)
        (options: ChatOptions | null)
        : struct (IEnumerable<ChatMessage> * (ChatOptions | null)) =
        let messages = ResizeArray<ChatMessage> messages

        if messages.Count = 0 || SingleCall.isSingle options then
            struct (messages, options)
        else
            match options with
            | null -> struct (markMessages messages options, options)
            | present ->
                match present.RawRepresentationFactory with
                | null -> struct (markMessages messages options, options)
                | factory ->
                    // The factory runs once, here. The adapter gets its result.
                    let raw = factory.Invoke client
                    let fixedOptions = present.Clone()
                    fixedOptions.RawRepresentationFactory <- fun _ -> raw

                    match raw with
                    | :? MessageCreateParams as raw when
                        raw.RawBodyData.ContainsKey "cache_control"
                        || raw.RawBodyData.Values |> Seq.exists containsMark
                        ->
                        struct (messages, fixedOptions)
                    | _ -> struct (markMessages messages options, fixedOptions)
