# CampusMesh (.NET + A2A)

A multi-agent university help desk. Each office's agent is an independent **A2A server** with its own
Agent Card, data and rules; the **Concierge** is the single A2A client that students talk to.
Built on the official A2A .NET SDK (`A2A` / `A2A.AspNetCore` 1.0.0-preview4, A2A spec v1.0), .NET 10.

| Project | Role | Built with | Address |
|---|---|---|---|
| `Concierge` | A2A client · web chat + console channel · safety, identity, routing, final answer | ASP.NET Core (+ optional Claude via `IChatClient`) | http://localhost:5000 |
| `RegistrarAgent` | `hold-status`, `deadlines`, `transcript`, internal `release-finance-hold` | A2A SDK | http://localhost:5001 |
| `FinanceAgent` | `fee-balance`, `payment-plan` (multi-turn, `input-required`) | A2A SDK | http://localhost:5002 |
| `ITHelpdeskAgent` | `password-reset`, `wifi-help`, `lms-access` | **Microsoft Agent Framework** + tools | http://localhost:5003 |
| `BankAgent` | Partner bank: `create-payment-link`, `confirm-payment` + simulated pay page | A2A SDK ("its own stack") | http://localhost:5004 |
| `CampusMesh.Shared` | Case data part, allowlist, auth tokens, streaming A2A client, LLM factory | | |

## Run

```powershell
.\run-all.ps1            # opens a window per agent, then the web chat at http://localhost:5000
.\run-all.ps1 -Console   # same, with the Concierge in the terminal
```

Or by hand: `dotnet run --project RegistrarAgent` (and Finance, ITHelpdesk, Bank), then
`cd Concierge; dotnet run` (web) or `dotnet run -- --console`.

Agent Cards: `http://localhost:500X/.well-known/agent-card.json`.

**Demo data:** student `S1001` has a finance hold and a 450 USD balance; `S1002` has neither.
The one-time code appears in the trace panel as a simulated SMS; set `$env:CAMPUSMESH_DEMO_OTP="111111"` to fix it.
Data lives in memory, so restart the agents to reset the demo.

### Optional: Claude for routing, languages and the IT agent

Without a key everything runs on rules. With a key:

```powershell
$env:ANTHROPIC_API_KEY = "sk-ant-..."
$env:CAMPUSMESH_MODEL = "claude-opus-5-5"   # default; claude-haiku-5-5 is much cheaper for routing
```

the Concierge picks skills with the LLM (from the skills listed in the Agent Cards; anything else is dropped),
replies in the student's language (Arabic, French, English), and the IT Helpdesk runs as a Microsoft Agent
Framework agent that calls its tools. `CAMPUSMESH_LLM=off` forces rules.

## Demo script (matches the slides)

| Type | Shows |
|---|---|
| `When is the add/drop deadline?` (twice) | A2A task → Registrar; second time served from cache |
| `I can't register for next term. It says my account is blocked.` → `S1001` → code | **Example 1 (slide 16)**: identity check → Registrar finds a finance hold (artifact) → Finance task pauses in `input-required` |
| `plan` | Finance streams "requesting a link from the bank…", Bank returns the payment link as an **artifact**, Finance pauses again |
| `paid` before paying | Bank says not received; task stays `input-required` |
| Open the link, click *Pay now*, then `paid` | Bank confirms → Finance asks Registrar to lift the hold → `completed`. Same `contextId` throughout |
| `What is my balance, and how do I connect to the wifi?` | Two agents called **in parallel** |
| `I forgot my password` | IT agent returns a reset link artifact |
| During a payment, type `cancel` | Task moves to `canceled` |
| `I'm overwhelmed and I can't cope anymore.` | **Example 2 (slide 17)**: caught before routing; no agent called; counselor ticket in `Concierge/handoff-queue.jsonl` |

## Where each phase lives

| Phase | What goes wrong → the fix | Code |
|---|---|---|
| **1 Building** | One job per agent; one owner per skill; A2A is the contract, not the code | Each `*Handler.Card()`; `AgentDirectory` refuses duplicate skill owners and hides `internal` skills; IT uses a different framework behind the same protocol |
| **2 Knowledge base** | Each agent owns its sources; live data; private data apart | `data/*.json` per agent with `owner`, `term`, `validUntil` (expired → task `failed`); private records only fetched after the identity check, per task |
| **3 Agent teamwork** | Allowlist + checked callers; hop limits and deadlines; send only what the task needs | `CampusRegistry` allowlists; `MeshAuth` bearer tokens checked by every agent (Registrar's `release-finance-hold` accepts only Finance; Bank accepts only Finance); `Mesh.MaxHops = 3`; 30 s deadline per task; `CaseData` carries case ID, student ref, skill, hop count only. The Bank never receives a student ID |
| **4 Runtime** | Replies are data, not orders; stream progress, work in parallel; cache | `ReplyGuard` drops instruction-like sentences from agent replies; translation prompt treats replies as data; `MeshClient` uses SSE streaming and surfaces progress; `Task.WhenAll` for multi-skill messages; `AnswerCache` for public answers |
| **5 Handoff** | Distress goes straight to people; staff get the full task history | `Safety` runs before everything; `Handoff.ToCounselor` (summary, language, channel) and `Handoff.ToStaff` (full A2A task history) on rejected/failed tasks or unavailable agents |

## Demo shortcuts (what production would use instead)

| Here | Production |
|---|---|
| Static bearer tokens in `MeshAuth` | OAuth 2 client credentials (Keycloak / Entra ID) + mTLS, signed Agent Cards (`AgentCard.Signatures`) |
| Console OTP / env var | Twilio Verify (or similar) through the CPaaS gateway |
| Web chat page | CPaaS channels: WhatsApp Cloud API, SMS, voice (speech-to-text) |
| JSON files, in-memory state, `InMemoryTaskStore` | Student information system / finance system via MCP servers; persistent task store |
| `handoff-queue.jsonl` | Ticketing (Zendesk) / Microsoft Teams |
| Keyword wellbeing check | Keyword list **plus** a classifier, reviewed by counseling staff |
