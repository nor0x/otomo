a multi ai agent workspace - similar to https://github.com/elie222/rakazo.

 
# Each Agent has...
- sandbox (similar to the architecture in https://github.com/lucasmeijer/AgentsInTheCloud)
    - sandboxes can be configured with scripts to be reused with the same configuration (for example pwsh pre-installed, environment variables set,..)
- it's own knowledge (RAG via litegraph https://github.com/litegraphdb/litegraph  (vector + graphrag) with https://github.com/xberg-io/xberg for the extraction))
- skills
- mcps
- instructions
- predefined output format / type
    - code artifact (with template option)
    - markdown
    - chart
    - pdf
    - word, excel, powerpoint
    - and so on.... can be defined by the user so that this agent always produces a predefined output result
- browser (headful / headless) for usage
- human in the loop channel to request inputs from the user or present options
- jobs / automations
- conversations history (multiple threads possible)
- durable harness (something like https://github.com/earendil-works/pi/tree/main/packages/durable for long running tasks and durable executions)
- logs
- model provider connection
    - openai
    - anthropic
    - openrouter
    - local
- with the ability to use an existing subscription (for example claude pro - similar to how https://github.com/lucasmeijer/AgentsInTheCloud does it)

# Agent Workspace
- collects status about available agents / running agents
- can request agent status
    - for subagent / orechstration
- can for execute stuff in agents sandboxes
- fully customizable to the user
    - also via agents
- shows a list of agents an their status
- provides a chat interface (with option to fallback to terminal if needed) with markdown support, attachements, slash commands
- can show artifacts created by agents
- settings for configuration

# architecture
the whole app can either be run in the cloud or on a VPS or as a native app (bundled HybridWebView inside a .NET MAUI app with MAUI for native interop and platform helpers). desktop and mobile support to also allow agent work on the go. the mobile app should be able to connect to a running otomo server (either cloud or local - for example via tailscale or similar)




# Stack
- svelte (typescript + vite)
- asp.net core web api
- dotnet
- dotnet maui (macOS AppKit and Linux backends via https://github.com/dotnet/maui-labs)
- Microsoft.Extensions.Ai
- litegraphdb 

# dev
one start script to launch everything for local dev
ci/cd via github actions for staging and release