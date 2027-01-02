// SPDX-License-Identifier: Apache-2.0
namespace Legate

open Microsoft.Extensions.AI

/// Reads and adds up the token counts of model calls.
module internal TokenUsage =

    /// The name under which the Anthropic SDK reports the input tokens it
    /// wrote to the prompt cache. UsageDetails has no property for them.
    [<Literal>]
    let CacheWriteCount = "CacheCreationInputTokens"

    /// No tokens spent.
    let zero: UsageSummary =
        {
            InputTokens = 0L
            OutputTokens = 0L
            CachedInputTokens = 0L
            CacheWriteInputTokens = 0L
        }

    /// True when no tokens were spent. Cached tokens are part of the input.
    /// <param name="usage">The usage to check.</param>
    let isZero (usage: UsageSummary) : bool =
        usage.InputTokens = 0L && usage.OutputTokens = 0L

    /// Adds two usages.
    /// <param name="left">The first usage.</param>
    /// <param name="right">The second usage.</param>
    let add (left: UsageSummary) (right: UsageSummary) : UsageSummary =
        {
            InputTokens = left.InputTokens + right.InputTokens
            OutputTokens = left.OutputTokens + right.OutputTokens
            CachedInputTokens = left.CachedInputTokens + right.CachedInputTokens
            CacheWriteInputTokens = left.CacheWriteInputTokens + right.CacheWriteInputTokens
        }

    /// Reads what a provider reported. Missing counts are zero.
    /// <param name="details">The reported usage, or null.</param>
    let ofDetails (details: UsageDetails | null) : UsageSummary =
        match details with
        | null -> zero
        | details ->
            let cacheWrites =
                match details.AdditionalCounts with
                | null -> 0L
                | counts ->
                    match counts.TryGetValue CacheWriteCount with
                    | true, count -> count
                    | false, _ -> 0L

            {
                InputTokens = details.InputTokenCount.GetValueOrDefault()
                OutputTokens = details.OutputTokenCount.GetValueOrDefault()
                CachedInputTokens = details.CachedInputTokenCount.GetValueOrDefault()
                CacheWriteInputTokens = cacheWrites
            }
