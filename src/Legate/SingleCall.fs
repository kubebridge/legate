// SPDX-License-Identifier: Apache-2.0
namespace Legate

open Microsoft.Extensions.AI

/// Model calls that Legate makes once and never continues, such as the one
/// for a session title. Providers that charge extra for writing to a prompt
/// cache skip it for these calls, because nothing reads the entry later.
module internal SingleCall =

    [<Literal>]
    let private Key = "legate:single_call"

    /// Creates the options of a single call.
    let options () : ChatOptions =
        let properties = AdditionalPropertiesDictionary()
        properties[Key] <- true
        ChatOptions(AdditionalProperties = properties)

    /// True for options that were created with <c>options</c>.
    /// <param name="options">The options of a model call, or null.</param>
    let isSingle (options: ChatOptions | null) : bool =
        match options with
        | null -> false
        | options ->
            match options.AdditionalProperties with
            | null -> false
            | properties -> properties.ContainsKey Key
