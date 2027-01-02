// SPDX-License-Identifier: Apache-2.0
module Legate.Llm.Anthropic.Tests.PromptCachingTests

open System
open System.Collections.Generic
open System.Net
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Anthropic.Models.Messages
open FsUnit.Xunit
open Legate
open Legate.Llm
open Microsoft.Extensions.AI
open Xunit

// Which parts of a request are marked for Anthropic's prompt cache. The
// tests read the body that goes over the wire.

// ──────────────────────────────────────────────────────────────────────────
// Helpers

/// Answers every request with the same reply and keeps the request body.
type private RecordingHandler() =
    inherit HttpMessageHandler()

    member val Body = "" with get, set

    override this.SendAsync(request: HttpRequestMessage, cancellationToken: CancellationToken) =
        task {
            match request.Content with
            | null -> ()
            | content ->
                let! body = content.ReadAsStringAsync cancellationToken
                this.Body <- body

            let response = new HttpResponseMessage(HttpStatusCode.OK)

            response.Content <-
                new StringContent(
                    """{"id":"msg_1","type":"message","role":"assistant","model":"claude-sonnet-5","content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":5,"cache_read_input_tokens":80,"cache_creation_input_tokens":15,"output_tokens":7}}""",
                    Encoding.UTF8,
                    "application/json"
                )

            return response
        }

/// The marked blocks of a request body in request order, each named by its
/// text, its call ID or its tool name, followed by the lifetime if one is set.
let private marksIn (body: string) : string list =
    use document = JsonDocument.Parse body

    let blocksOf (element: JsonElement) (name: string) =
        match element.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.Array -> List.ofSeq (value.EnumerateArray())
        | _ -> []

    let textOf (element: JsonElement) (name: string) =
        match element.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.String -> Some(string (value.GetString()))
        | _ -> None

    [
        yield! blocksOf document.RootElement "tools"
        yield! blocksOf document.RootElement "system"

        for message in blocksOf document.RootElement "messages" do
            yield! blocksOf message "content"
    ]
    |> List.choose (fun block ->
        match block.TryGetProperty "cache_control" with
        | true, mark when mark.ValueKind = JsonValueKind.Object ->
            let name =
                [
                    "text"
                    "tool_use_id"
                    "name"
                    "type"
                ]
                |> List.pick (fun key -> textOf block key)

            match textOf mark "ttl" with
            | Some lifetime -> Some $"{name} ({lifetime})"
            | None -> Some name
        | _ -> None)

/// Sends one request through the provider and returns its body.
let private sendWith
    (configure: AnthropicLlmOptions -> unit)
    (options: ChatOptions | null)
    (history: ChatMessage list)
    : string =
    let settings = AnthropicLlmOptions(ApiKey = "test-key")
    configure settings
    use handler = new RecordingHandler()
    let provider = AnthropicProvider.CreateForTests(settings, handler)

    use client =
        provider.CreateChatClient(ModelReference.Parse "anthropic/claude-sonnet-5", LlmProviderOptions())

    client.GetResponseAsync(ResizeArray history, options, CancellationToken.None).GetAwaiter().GetResult()
    |> ignore

    handler.Body

let private send (options: ChatOptions | null) (history: ChatMessage list) : string = sendWith ignore options history

let private message (role: ChatRole) (contents: AIContent list) : ChatMessage = ChatMessage(role, ResizeArray contents)

let private system (text: string) = ChatMessage(ChatRole.System, text)
let private user (text: string) = ChatMessage(ChatRole.User, text)
let private assistant (text: string) = ChatMessage(ChatRole.Assistant, text)

let private call (id: string) : AIContent =
    FunctionCallContent(id, "lookup", Dictionary<string, obj>())

let private result (id: string) : ChatMessage =
    message
        ChatRole.Tool
        [
            FunctionResultContent(id, $"result of {id}")
        ]

let private toolNamed (name: string) (properties: (string * obj) list) : AITool =
    AIFunctionFactory.Create(
        Func<string>(fun () -> "ok"),
        AIFunctionFactoryOptions(Name = name, AdditionalProperties = readOnlyDict properties)
    )

let private optionsWith (tools: AITool list) : ChatOptions = ChatOptions(Tools = ResizeArray tools)

/// A text that the app marks itself.
let private markedByApp (text: string) (lifetime: Ttl) : AIContent =
    AIContentCacheExtensions.WithCacheControl(TextContent text, Nullable lifetime)

// ──────────────────────────────────────────────────────────────────────────
// What Legate marks

[<Fact>]
let ``The first call of a session marks the system prompt and the prompt`` () =
    [ system "Help customers."; user "Hi" ]
    |> send (optionsWith [ toolNamed "lookup" [] ])
    |> marksIn
    |> should equal [ "Help customers."; "Hi" ]

[<Fact>]
let ``The next call of a turn marks where the last one ended and where it ends itself`` () =
    [
        system "Help customers."
        user "First question"
        assistant "First answer"
        user "Second question"
        message
            ChatRole.Assistant
            [
                TextContent "Let me check."
                call "c1"
            ]
        result "c1"
        message ChatRole.Assistant [ call "c2" ]
        result "c2"
    ]
    |> send null
    |> marksIn
    |> should
        equal
        [
            "Help customers."
            "Second question"
            "c1"
            "c2"
        ]

[<Fact>]
let ``Many parallel calls do not hide where the last call ended`` () =
    let ids = [ for i in 1..15 -> $"c{i}" ]

    [
        system "Help customers."
        user "Check all orders"
        message ChatRole.Assistant (ids |> List.map call)
        yield! ids |> List.map result
    ]
    |> send null
    |> marksIn
    |> should
        equal
        [
            "Help customers."
            "Check all orders"
            "c15"
        ]

[<Fact>]
let ``A new turn marks the previous prompt`` () =
    [
        system "Help customers."
        user "First question"

        for i in 1..12 do
            message ChatRole.Assistant [ call $"c{i}" ]
            result $"c{i}"

        assistant "First answer"
        user "Second question"
    ]
    |> send null
    |> marksIn
    |> should
        equal
        [
            "Help customers."
            "First question"
            "c12"
            "Second question"
        ]

[<Fact>]
let ``A prompt that ends with an image is marked on the image`` () =
    [
        message
            ChatRole.User
            [
                TextContent "What is this?"
                DataContent(ReadOnlyMemory [| 1uy; 2uy |], "image/png")
            ]
    ]
    |> send null
    |> marksIn
    |> should equal [ "image" ]

[<Fact>]
let ``The streaming path marks the same parts`` () =
    use handler = new RecordingHandler()

    let provider =
        AnthropicProvider.CreateForTests(AnthropicLlmOptions(ApiKey = "test-key"), handler)

    use client =
        provider.CreateChatClient(ModelReference.Parse "anthropic/claude-sonnet-5", LlmProviderOptions())

    let updates =
        client.GetStreamingResponseAsync(
            ResizeArray [ system "Help customers."; user "Hi" ],
            ChatOptions(),
            CancellationToken.None
        )

    let enumerator = updates.GetAsyncEnumerator CancellationToken.None
    enumerator.MoveNextAsync().AsTask().GetAwaiter().GetResult() |> ignore
    enumerator.DisposeAsync().AsTask().GetAwaiter().GetResult()

    marksIn handler.Body |> should equal [ "Help customers."; "Hi" ]

[<Fact>]
let ``The marks stay out of the messages of the session`` () =
    let history =
        [
            system "Help customers."
            user "Hi"
            message ChatRole.Assistant [ call "c1" ]
            result "c1"
        ]

    let first = send null history
    marksIn first |> should equal [ "Help customers."; "Hi"; "c1" ]

    for message in history do
        for content in message.Contents do
            content.AdditionalProperties |> should be Null

    send null history |> should equal first

[<Fact>]
let ``A failed tool call is still sent as an error`` () =
    let failed =
        FunctionResultContent("c1", "no access", Exception = Exception "no access")

    let body =
        [
            user "Hi"
            message ChatRole.Assistant [ call "c1" ]
            message ChatRole.Tool [ failed ]
        ]
        |> send null

    marksIn body |> should equal [ "Hi"; "c1" ]
    body |> should haveSubstring "\"is_error\":true"

// ──────────────────────────────────────────────────────────────────────────
// What Legate leaves alone

[<Fact>]
let ``Without PromptCaching only the marks of the app are sent`` () =
    let withoutCaching history =
        sendWith (fun settings -> settings.PromptCaching <- false) null history

    [ system "Help customers."; user "Hi" ]
    |> withoutCaching
    |> marksIn
    |> should be Empty

    [
        system "Help customers."
        message ChatRole.User [ markedByApp "Hi" Ttl.Ttl5m ]
    ]
    |> withoutCaching
    |> marksIn
    |> should equal [ "Hi (5m)" ]

[<Fact>]
let ``A single call of Legate is not marked`` () =
    [ system "Write a title."; user "Hi" ]
    |> send (SingleCall.options ())
    |> marksIn
    |> should be Empty

[<Fact>]
let ``Marks of the app count towards the limit of four`` () =
    let options =
        optionsWith
            [
                toolNamed
                    "first"
                    [
                        "CacheControl", CacheControlEphemeral()
                    ]
                toolNamed "second" []
            ]

    [
        system "Help customers."
        message
            ChatRole.User
            [
                markedByApp "A long document" Ttl.Ttl5m
                TextContent "Summarise it"
            ]
        message ChatRole.Assistant [ call "c1" ]
        result "c1"
        message ChatRole.Assistant [ call "c2" ]
        result "c2"
    ]
    |> send options
    |> marksIn
    |> should
        equal
        [
            "first"
            "A long document (5m)"
            "c1"
            "c2"
        ]

[<Fact>]
let ``Nothing is added when the app uses all four marks`` () =
    let texts = [ "one"; "two"; "three"; "four" ]

    [
        system "Help customers."
        message
            ChatRole.User
            [
                for text in texts -> markedByApp text Ttl.Ttl5m
            ]
        assistant "Done"
        user "Thanks"
    ]
    |> send null
    |> marksIn
    |> should equal [ for text in texts -> $"{text} (5m)" ]

[<Fact>]
let ``No mark is added before one for an hour`` () =
    [
        system "Help customers."
        message
            ChatRole.User
            [
                markedByApp "A long document" Ttl.Ttl1h
            ]
        assistant "Read it"
        user "Summarise it"
    ]
    |> send null
    |> marksIn
    |> should
        equal
        [
            "A long document (1h)"
            "Summarise it"
        ]

[<Fact>]
let ``Nothing is added when the raw request already has marks`` () =
    let mutable created = 0

    let options = ChatOptions()

    options.RawRepresentationFactory <-
        fun _ ->
            created <- created + 1

            MessageCreateParams(
                MaxTokens = 100L,
                Model = "claude-sonnet-5",
                Messages = ResizeArray<MessageParam>(),
                System =
                    MessageCreateParamsSystem(
                        ResizeArray
                            [
                                TextBlockParam(Text = "From the app", CacheControl = CacheControlEphemeral())
                            ]
                    )
            )

    [ system "Help customers."; user "Hi" ]
    |> send options
    |> marksIn
    |> should equal [ "From the app" ]

    created |> should equal 1

// ──────────────────────────────────────────────────────────────────────────
// Usage

[<Fact>]
let ``Cached tokens are part of the input and reported on their own`` () =
    use handler = new RecordingHandler()

    let provider =
        AnthropicProvider.CreateForTests(AnthropicLlmOptions(ApiKey = "test-key"), handler)

    use client =
        provider.CreateChatClient(ModelReference.Parse "anthropic/claude-sonnet-5", LlmProviderOptions())

    let response =
        client.GetResponseAsync(ResizeArray [ user "Hi" ], null, CancellationToken.None).GetAwaiter().GetResult()

    TokenUsage.ofDetails response.Usage
    |> should
        equal
        {
            InputTokens = 100L
            OutputTokens = 7L
            CachedInputTokens = 80L
            CacheWriteInputTokens = 15L
        }
