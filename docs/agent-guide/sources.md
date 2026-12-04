# Sources and provenance

Reviewed 2026-12-04. The local skills describe Lucky5's implementation. These upstream references document the supporting tool behavior.

| Application in Lucky5 | Source |
|---|---|
| Portable skill directory, frontmatter and optional resources | [Agent Skills specification](https://agentskills.io/specification) |
| Cross-agent discovery and context imports | [AGENTS.md](https://agents.md/), [Copilot agent skills](https://docs.github.com/en/copilot/concepts/customizations/agent-skills), [Gemini project context](https://geminicli.com/docs/cli/gemini-md/) |
| Clean install from a committed npm lockfile and one setup path in the container | [npm ci](https://docs.npmjs.com/cli/v11/commands/npm-ci/), [devcontainer lifecycle](https://containers.dev/implementors/json_reference/) |
| Browser assertions, touch profiles and trace artifacts | [Playwright practices](https://playwright.dev/docs/best-practices), [device emulation](https://playwright.dev/docs/emulation), [trace viewer](https://playwright.dev/docs/trace-viewer) |
| Android device inspection | [OpenAI Android emulator QA, revision 981b02c](https://github.com/openai/plugins/blob/981b02c0c44058b595f3b4180002c3ae3c806d40/plugins/test-android-apps/skills/android-emulator-qa/SKILL.md) |
| Resume after browser animations pause or hub transport reconnects | [MDN Page Visibility](https://developer.mozilla.org/en-US/docs/Web/API/Page_Visibility_API), [Microsoft SignalR JavaScript client](https://learn.microsoft.com/en-us/aspnet/core/signalr/javascript-client?view=aspnetcore-10.0) |
| Atomic ledger posting, concurrency and retry boundaries | [EF Core transactions](https://learn.microsoft.com/en-us/ef/core/saving/transactions), [PostgreSQL isolation](https://www.postgresql.org/docs/current/transaction-iso.html) |
| Trace a command through settlement and notification | [OpenTelemetry .NET instrumentation](https://opentelemetry.io/docs/languages/dotnet/instrumentation/) |

## Vendored reference

The [.NET Web API skill](../../.agents/skills/dotnet-webapi/SKILL.md) is copied from `plugins/dotnet-aspnetcore/skills/dotnet-webapi/SKILL.md` at commit `1f140e794226d096eef7096b87bb28b4269da9a1`. Its [MIT license](../../.agents/skills/dotnet-webapi/LICENSE) accompanies it. To update, review the new upstream diff and license, replace the local copies, update this revision, and run `skills-check`. Apply its general advice in the context of Lucky5's existing controller envelopes and compatibility contracts. [Pinned upstream file](https://github.com/dotnet/skills/blob/1f140e794226d096eef7096b87bb28b4269da9a1/plugins/dotnet-aspnetcore/skills/dotnet-webapi/SKILL.md)
