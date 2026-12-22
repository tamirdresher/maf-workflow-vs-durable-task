# Durable Task versus MAF Workflows: executable comparisons

Standalone runnable companion to [Do I Really Need an Agent Workflow? I Already Have async/await](https://www.tamirdresher.com/blog/2026/12/22/do-i-really-need-an-agent-workflow) (companion article; publication may be pending); not a production support/payment system. All model responses and customer information are scripted. Actual Microsoft workflow runtimes, Durable Agents, and a local Durable Task Scheduler emulator execute the coordination. No Azure resources, model credentials, external payments, or company data are used.

## Versions

Verified on **2026-12-22** with .NET SDK **10.0.405**, targeting `net10.0`. These were the current public stable direct-package versions when queried; they are pinned, not floating:

| Direct dependency | Version |
| --- | --- |
| [Microsoft.Agents.AI.Workflows](https://www.nuget.org/packages/Microsoft.Agents.AI.Workflows/1.29.0) | 1.29.0 |
| [Microsoft.Agents.AI.DurableTask](https://www.nuget.org/packages/Microsoft.Agents.AI.DurableTask/1.16.1) | 1.16.1 |
| [Microsoft.DurableTask.Worker.AzureManaged](https://www.nuget.org/packages/Microsoft.DurableTask.Worker.AzureManaged/1.28.0) | 1.28.0 |
| [Microsoft.DurableTask.Client.AzureManaged](https://www.nuget.org/packages/Microsoft.DurableTask.Client.AzureManaged/1.28.0) | 1.28.0 |
| [Microsoft.Extensions.Hosting](https://www.nuget.org/packages/Microsoft.Extensions.Hosting/11.0.1) | 11.0.1 |

`packages.lock.json` pins transitive dependencies. The fresh package audit reported no known vulnerable packages, including transitives; that is not a guarantee of absence of vulnerabilities. Non-vulnerable transitives remain at the versions resolved by these packages, not necessarily their newest releases. Hosting 11.0.1 restored and executed with this `net10.0` sample. No warning suppressions or audit exclusions are configured.

## Run locally (PowerShell)

Start Docker first. Use an unused pair of loopback ports:

```powershell
$image = "mcr.microsoft.com/dts/dts-emulator@sha256:e883ec67fa5adec9400f7389d44c851ad5353b686b69a66139770b1f908c0f35"
$emulator = docker run -d -p 127.0.0.1:18080:8080 -p 127.0.0.1:18082:8082 $image
if ($LASTEXITCODE -ne 0) { throw "Emulator startup failed" }
try {
    $env:DURABLE_TASK_SCHEDULER_CONNECTION_STRING = "Endpoint=http://127.0.0.1:18080;TaskHub=default;Authentication=None"
    # Wait until this emulator's dashboard responds before starting the worker.
    $ready = $false
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        try {
            $ready = (Invoke-WebRequest http://127.0.0.1:18082 -TimeoutSec 2).StatusCode -eq 200
            if ($ready) { break }
        } catch { }
        Start-Sleep -Seconds 1
    }
    if (-not $ready) { throw "Emulator did not become ready" }
    dotnet restore --configfile .\NuGet.Config --locked-mode -p:TreatWarningsAsErrors=true
    if ($LASTEXITCODE -ne 0) { throw "Restore failed" }
    dotnet build --no-restore --warnaserror
    if ($LASTEXITCODE -ne 0) { throw "Build failed" }
    dotnet run --no-build
    if ($LASTEXITCODE -ne 0) { throw "Comparison failed" }
    # These are two separate executable processes, with the same scheduler kept alive:
    dotnet run --no-build -- --support-start
    if ($LASTEXITCODE -ne 0) { throw "Wait setup failed" }
    dotnet run --no-build -- --support-resume
    if ($LASTEXITCODE -ne 0) { throw "Recovery failed" }
}
finally { docker rm -f $emulator }
```

The emulator dashboard is at `http://127.0.0.1:18082`. The project-local `NuGet.Config` uses only public nuget.org. The commands explicitly select the owned local emulator, overriding inherited settings. If using different ports, change both the Docker bindings and connection/dashboard URLs. Live Azure was **not** tested. Do not point this fixture at a production task hub.

For just the review cases, invalid-review failures and missing-input failure, run `dotnet run --no-build -- --review-only` against the local emulator. `NativeReviewOrchestrator` derives from `TaskOrchestrator<DocumentRequest, ReviewDraft>` and receives its topic request in `RunAsync`. Registration keeps the runtime task name `NativeReview`; the graph remains `ReviewGraph`.

Researcher and Writer accept ordinary task prompts and return response text. The orchestration/executors own the round, research, previous draft and feedback, with at most three writing/review rounds. Reviewer alone uses the supported `RunAsync<ReviewDecision>` / `.Result` API: `Approved` and `Feedback` are required JSON properties, and null decisions or empty feedback fail. `JsonSerializerOptions.Web` matches the scripted camelCase replies. This small response contract does not require prompt JSON and does not change automatic durable persistence serialization. Offline approval timing lives in `ScriptedAgents.DocumentCases`, not the document request or model prompts.

## What the executable verifies

* Research → writing → review: first-round approval, third-round approval, no approval, and approval beyond the three-round cap. Native Durable Agents and the MAF typed graph return identical business results. The graph also runs in-process. Agent-call observations verify one research call, the writing/review bound, topic and research propagation, and previous draft/feedback reaching revisions. Malformed, null, missing-property, wrongly typed and empty-feedback review replies fail in all three execution paths.
* Native support: Triage → Technical → Billing → Refund; a durable request for missing customer information; worker-host recreation and separate-process recovery at that wait; rejected transitions; bounded termination; preserved relevant context. The wait is seconds, not literally days.
* General MAF handoff: allowed tools, specialist selection, shared conversation, follow-up returning to Refund, invalid transfer, autonomous continuation cap, and checkpoint reconstruction with stable `support-{participant}-v1` IDs. Reconstructed execution invokes only Refund and retains the original customer context.
* **Direct-client chat-turn interoperability probe:** the released durable `IWorkflowClient` seeds one input but injects no `TurnToken`. `HandoffStart` buffers; string/chat-list calls complete empty with zero agent invocations. An open local stream also buffers without a token; explicit `TurnToken` and general `RunAsync` drive the graph. This is not categorical unavailability of durable handoff composition.
* **Qualified positive hosted counterexample:** actual `Handoff.AsAIAgent` behind a Durable Agent reached the native human wait after one earlier local workflow execution, then recovered the same instance in a distinct unwarmed PID using stable participant IDs. Cold standalone execution still returned only Triage. Historical failures remain evidence. Cause unknown; warmup is a diagnostic control, **not** a production fix or a cold-start-safe support implementation.
* Configured customer A/B: fan-out/fan-in and the B human-approval request/response, with **immediate report-result** parity. Native waits have a two-day timeout; ordinary durable `RequestPort` has no built-in timeout. Deadline parity/expiry was not tested. Missing/unknown dependencies fail validation; this is not a general graph language.
* Planner → parallel research → synthesis: native/in-process/durable result parity; general workflow-as-agent chat protocol, multiple turns, session serialization, and embedding in another workflow. A custom native `IChatClient`/`AIAgent` adapter is explicitly application code.
* Durable outer workflow invoking a workflow-host agent: works with a generated agent ID. The **inner** graph still runs in the general in-process execution environment; this is not proof of independently scheduled durable inner supersteps. A friendly non-GUID explicit agent ID exposed a durable-name mapping limitation in an earlier probe; the final example uses the working generated-ID path.
* Native order orchestration invokes a separate durable fraud graph through an **application activity/client bridge**; fulfillment and rejection/compensation are exercised. Reservation/charge effects use a **process-local simulated idempotency ledger**, not an external payment service.
* Overlapping executor/activity simulated I/O is observed. No throughput, performance ranking, or cost benchmark is claimed.

## Important boundaries

`DocumentResearchStep`, `DocumentWritingStep`, `DocumentReviewStep` and `FraudAgentStep` run local scripted `ChatClientAgent`s inside durable activities. Native review/support use actual `DurableAIAgent` entities. Equal business results do **not** imply identical session lifetime, replay granularity, or scheduling.

`BatchAggregator` is an application compatibility adapter: the general runtime delivers individual fan-in messages, while this durable extension batches serialized messages. Strong record messages avoid raw-string serialization differences; a returning terminal executor supplies the durable result.

With Workflows 1.29.0, reusing a workflow containing shared non-resettable executors fails its ownership check. Independent document cases construct fresh graphs. `Graphs.Research` uses supported `BindExecutor` factories for fresh executor instances on subsequent agent turns; workflow-context state still restores from the checkpoint. This is executor ownership, not a new business/replay boundary or independently durable inner graph.

`Workflow.AsAIAgent` requires the chat protocol (`List<ChatMessage>` and `TurnToken`), not just any `WorkflowBuilder` graph. `ChatResearchPlanner` implements that protocol. The released durable client does not implement the general `IWorkflowExecutionEnvironment` contract.

Business authorization, authenticated/event-correlated human responses, total handoff budgets, context bounds/compaction, config persistence and schema/version pinning, retries/deadlines, and external side-effect idempotency are application responsibilities. An agent assessment never authorizes a refund or charge. The bridge's process-local deduplication does **not** solve crash-safe child admission, cancellation propagation, or production payment idempotency.

The order retry policy and five-minute deadline are compiled; the deadline-expiry branch and mid-payment failures were not exercised. Recovery testing covers a quiescent durable support wait, not an arbitrary kill during model/tool execution. Live Azure/provider failover, live LLM tool selection, topology migration, production authorization, and load were not tested.

## Opt-in hosted handoff diagnostic — not production initialization

Keep an **owned local** emulator running and explicitly set its connection. Each command below launches a new process:

```powershell
$env:DURABLE_TASK_SCHEDULER_CONNECTION_STRING = "Endpoint=http://127.0.0.1:18080;TaskHub=default;Authentication=None"
dotnet run --no-build -- --hosted-handoff-start
# Cold observation: Triage-only completion; no human wait in the tested fixture.
dotnet run --no-build -- --hosted-handoff-start --diagnostic-local-warmup
dotnet run --no-build -- --hosted-handoff-resume
# Warm first PID, then a different unwarmed PID restores the same checkpoint and invokes only Refund.
```

The warmup is exactly one independent **local workflow execution before durable hosting**. It is not part of normal registration or the default suite. The optional `--diagnostic-client-preflight` and `--diagnostic-protocol-preflight` controls each retained the cold result; they do not establish a root cause or fix. Pin participant IDs, topology, and package/config revision **before** first execution; reconstructed identity is not topology migration.

The diagnostic stores a local `.state` receipt and records **raw** responses, including intermediate/repeated messages. Its information/completion marker fields are scripted observations, not structured business results, final-answer selection, or refund authority. The **native outer** owns the human wait and two-day timeout. No independently durable inner-executor scheduling or reliable cold-start behavior is promised.

## Files to read

`Native.cs` holds imperative orchestrations; `Graphs.cs` holds typed executors/topologies; `Handoffs.cs` pins the general handoff participants’ versioned IDs. `RuntimeHost.cs` shows registration and the application bridge. `Program.cs` is the assertion runner. `ProcessRecovery.cs` and `EmbeddingProbe.cs` isolate lifecycle checks; `HostedHandoffDiagnostic.cs` is the explicit cold/warm/reconstruction diagnostic.

The fresh 2026-12-22 run recorded **136** assertion observations across the full suite and **95** in a separate `--review-only` run. These are assertion counts, not distinct scenario counts. Both completed without unexpected failures; intentionally invalid review replies, disallowed transitions and invalid profiles are expected negative cases. The build had **0 warnings and 0 errors**, and the existing warning-level analyzer check passed. The separate-process native wait/resume and the opt-in cold/warm hosted diagnostics were also rerun with the versions above. Cold remained Triage-only; warm reached the human wait and a different unwarmed process resumed only Refund. The historical 53-assertion run is not the current suite. The hosted cold-start qualification above must not be read as a reliable startup recipe.

To recheck package and analyzer status:

```powershell
dotnet list package --outdated --include-transitive
dotnet list package --vulnerable --include-transitive
dotnet format .\Comparison.csproj --no-restore --verify-no-changes --severity warn
```

Copyright remains with the author. All rights reserved; no open-source license grant is made by this sample.
