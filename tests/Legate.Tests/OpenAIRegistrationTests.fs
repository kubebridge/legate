// SPDX-License-Identifier: Apache-2.0
module Legate.Tests.OpenAIRegistrationTests

open System
open System.Collections.Generic
open FsUnit.Xunit
open Legate
open Legate.Llm.OpenAI
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Xunit

// Registration coverage for every preset: AddOpenAI, AddAnthropicCompatible,
// AddOllamaCloud, and AddOpenAICompatible bind Legate:Llm:Providers:<Name>
// and register one provider instance. Scripted transports only; the canned
// key never leaves the test.

// ──────────────────────────────────────────────────────────────────────────
// Helpers

/// Builds the application configuration root from in-memory pairs.
let private buildConfig (pairs: (string * string) seq) : IConfiguration =
    let keyValues =
        pairs
        |> Seq.map (fun (key, value) -> KeyValuePair<string, string>(key, value))
        |> Seq.toArray

    ConfigurationBuilder().AddInMemoryCollection(keyValues).Build() :> IConfiguration

/// Registers through the callback and returns the single provider.
let private registerSingle (configure: LegateBuilder -> unit) : ILlmProvider =
    let services = ServiceCollection()
    let builder = LegateBuilder(services)
    configure builder

    use provider = services.BuildServiceProvider()
    provider.GetServices<ILlmProvider>() |> Seq.exactlyOne

// ──────────────────────────────────────────────────────────────────────────
// Presets

[<Fact>]
let ``AddOpenAI registers the OpenAI preset bound from configuration`` () =
    let config =
        buildConfig
            [
                "Legate:Llm:Providers:OpenAI:ApiKey", "canned-key"
            ]

    let provider = registerSingle (fun builder -> builder.Llm.AddOpenAI(config))

    provider.Id |> should equal "openai"
    provider.DefaultModel |> should equal "gpt-4o-mini"
    provider.Capabilities.Streaming |> should equal true
    provider.Capabilities.ToolCalling |> should equal true

[<Fact>]
let ``AddOpenAI honours configuration overrides`` () =
    let config =
        buildConfig
            [
                "Legate:Llm:Providers:OpenAI:ApiKey", "canned-key"
                "Legate:Llm:Providers:OpenAI:DefaultModel", "gpt-4o"
                "Legate:Llm:Providers:OpenAI:Endpoint", "http://127.0.0.1:11434/v1"
            ]

    let provider = registerSingle (fun builder -> builder.Llm.AddOpenAI(config))

    provider.DefaultModel |> should equal "gpt-4o"

[<Fact>]
let ``AddOpenAI honours the configure callback`` () =
    let config =
        buildConfig
            [
                "Legate:Llm:Providers:OpenAI:ApiKey", "canned-key"
            ]

    let provider =
        registerSingle (fun builder ->
            builder.Llm.AddOpenAI(
                config,
                Action<OpenAICompatibleProviderOptions>(fun options -> options.DefaultModel <- "gpt-4o")
            ))

    provider.DefaultModel |> should equal "gpt-4o"

[<Fact>]
let ``AddAnthropicCompatible registers the Anthropic preset`` () =
    let config =
        buildConfig
            [
                "Legate:Llm:Providers:Anthropic:ApiKey", "canned-key"
            ]

    let provider =
        registerSingle (fun builder -> builder.Llm.AddAnthropicCompatible(config))

    provider.Id |> should equal "anthropic"
    provider.DefaultModel |> should equal "claude-sonnet"

[<Fact>]
let ``AddOllamaCloud registers the cloud preset`` () =
    let config =
        buildConfig
            [
                "Legate:Llm:Providers:OllamaCloud:ApiKey", "canned-key"
            ]

    let provider = registerSingle (fun builder -> builder.Llm.AddOllamaCloud(config))

    provider.Id |> should equal "ollamacloud"
    provider.DefaultModel |> should equal "gpt-oss:120b"

[<Fact>]
let ``AddOpenAICompatible registers a named endpoint`` () =
    let config =
        buildConfig
            [
                "Legate:Llm:Providers:Acme:ApiKey", "canned-key"
                "Legate:Llm:Providers:Acme:DefaultModel", "acme-large"
            ]

    let provider =
        registerSingle (fun builder -> builder.Llm.AddOpenAICompatible(config, "acme", "http://127.0.0.1:11434/v1"))

    provider.Id |> should equal "acme"
    provider.DefaultModel |> should equal "acme-large"

[<Fact>]
let ``AddOpenAICompatible takes the model from the configure callback`` () =
    let config =
        buildConfig
            [
                "Legate:Llm:Providers:Acme:ApiKey", "canned-key"
            ]

    let provider =
        registerSingle (fun builder ->
            builder.Llm.AddOpenAICompatible(
                config,
                "acme",
                "http://127.0.0.1:11434/v1",
                Action<OpenAICompatibleProviderOptions>(fun options -> options.DefaultModel <- "acme-large")
            ))

    provider.DefaultModel |> should equal "acme-large"

[<Fact>]
let ``AddOpenAICompatible without a model fails validation`` () =
    let config =
        buildConfig
            [
                "Legate:Llm:Providers:Acme:ApiKey", "canned-key"
            ]

    let services = ServiceCollection()
    let builder = LegateBuilder(services)

    Assert.Throws<InvalidOperationException>(fun () ->
        builder.Llm.AddOpenAICompatible(config, "acme", "http://127.0.0.1:11434/v1"))
    |> ignore

[<Theory>]
[<InlineData("")>]
[<InlineData("has space")>]
[<InlineData("has/slash")>]
let ``AddOpenAICompatible rejects bad provider names`` (name: string) =
    let config =
        buildConfig
            [
                "Legate:Llm:Providers:Acme:ApiKey", "canned-key"
            ]

    let services = ServiceCollection()
    let builder = LegateBuilder(services)

    Assert.Throws<ArgumentException>(fun () ->
        builder.Llm.AddOpenAICompatible(config, name, "http://127.0.0.1:11434/v1"))
    |> ignore

[<Fact>]
let ``Two presets register side by side`` () =
    let config =
        buildConfig
            [
                "Legate:Llm:Providers:OpenAI:ApiKey", "canned-key"
                "Legate:Llm:Providers:Anthropic:ApiKey", "canned-key"
            ]

    let services = ServiceCollection()
    let builder = LegateBuilder(services)

    builder.Llm.AddOpenAI(config)
    builder.Llm.AddAnthropicCompatible(config)

    use provider = services.BuildServiceProvider()

    provider.GetServices<ILlmProvider>()
    |> Seq.map (fun registered -> registered.Id)
    |> Set.ofSeq
    |> should equal (Set.ofList [ "anthropic"; "openai" ])

// ──────────────────────────────────────────────────────────────────────────
// Without a configuration argument

/// Registers through the callback in a container that holds the application's
/// configuration, as every host builder's does.
let private registerInHost (config: IConfiguration) (configure: LegateBuilder -> unit) : ILlmProvider =
    registerSingle (fun builder ->
        builder.Services.AddSingleton<IConfiguration>(config) |> ignore
        configure builder)

[<Fact>]
let ``AddOpenAI reads the application configuration`` () =
    let config =
        buildConfig
            [
                "Legate:Llm:Providers:OpenAI:DefaultModel", "gpt-4o"
            ]

    let provider = registerInHost config (fun builder -> builder.Llm.AddOpenAI())

    provider.Id |> should equal "openai"
    provider.DefaultModel |> should equal "gpt-4o"

[<Fact>]
let ``AddOpenAI still reads a lower-case section`` () =
    let config =
        buildConfig
            [
                "Legate:Llm:Providers:openai:DefaultModel", "gpt-4o"
            ]

    let provider = registerInHost config (fun builder -> builder.Llm.AddOpenAI())

    provider.DefaultModel |> should equal "gpt-4o"

[<Fact>]
let ``AddOpenAI prefers the section given to UseConfiguration`` () =
    let application =
        buildConfig
            [
                "Legate:Llm:Providers:OpenAI:DefaultModel", "from-application"
            ]

    let chosen =
        buildConfig
            [
                "Agents:Llm:Providers:OpenAI:DefaultModel", "from-section"
            ]

    let provider =
        registerInHost application (fun builder ->
            builder.Llm.AddOpenAI()
            builder.UseConfiguration(chosen.GetSection "Agents"))

    provider.DefaultModel |> should equal "from-section"

[<Fact>]
let ``AddOpenAI works without any configuration`` () =
    let provider = registerSingle (fun builder -> builder.Llm.AddOpenAI())

    provider.DefaultModel |> should equal "gpt-4o-mini"

[<Fact>]
let ``AddOpenAI takes an F# function without a configuration`` () =
    let provider =
        registerSingle (fun builder -> builder.Llm.AddOpenAI(fun options -> options.DefaultModel <- "gpt-4o"))

    provider.DefaultModel |> should equal "gpt-4o"

[<Fact>]
let ``The other presets need no configuration argument`` () =
    let services = ServiceCollection()
    let builder = LegateBuilder(services)

    builder.Llm.AddAnthropicCompatible()
    builder.Llm.AddOllamaCloud()
    builder.Llm.AddOpenAICompatible("Acme", "http://127.0.0.1:11434/v1", fun options -> options.DefaultModel <- "large")

    use provider = services.BuildServiceProvider()

    provider.GetServices<ILlmProvider>()
    |> Seq.map (fun registered -> registered.Id)
    |> List.ofSeq
    |> should equal [ "anthropic"; "ollamacloud"; "acme" ]

[<Fact>]
let ``AddOpenAICompatible names its section as the host wrote it`` () =
    let error =
        Assert.ThrowsAny<InvalidOperationException>(fun () ->
            registerSingle (fun builder -> builder.Llm.AddOpenAICompatible("Acme", "http://127.0.0.1:11434/v1"))
            |> ignore)

    error.Message
    |> should equal "Invalid Legate:Llm:Providers:Acme: DefaultModel must be a non-empty string."

[<Fact>]
let ``A missing key names the setting`` () =
    let provider = registerSingle (fun builder -> builder.Llm.AddOpenAI())

    let error =
        Assert.Throws<ProviderException>(fun () ->
            provider.CreateChatClient(ModelReference.Parse "openai/gpt-4o-mini", null)
            |> ignore)

    error.Message.Contains("set Legate:Llm:Providers:OpenAI:ApiKey")
    |> should equal true
