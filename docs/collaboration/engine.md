# Rooms turn scheduling

This draft contains executable acceptance scenarios for the private, read-only Roundtable pilot. The test executable creates its clock, providers and journal in memory. It exercises the behavior proposed for contract version 1 while C01 is under review. Run it with .NET 10 from the repository root.

```sh
dotnet run --project tests/Poe.Collaboration.Engine.Tests -c Release
```

## What a participant sees

The coordinator records a fixed initial message cutoff when a room starts. Both initial seats use that cutoff, including after the coordinator restarts between them. Each seat sees only same-room broadcasts and notes it sent or received. Operator-only material stays private. A message submitted during the initial assessments waits for the peer phase.

In each later round, A then B can read eligible prior contributions. Provider output can propose a reply to an included same-room message or a message to a participant. The trusted coordinator sets the effective sender and turn phase. It drops an invalid routing suggestion and records a reason. The fixture treats received text as data. A suggestion to grant tools or schedule more turns never creates a dispatch.

The default plan consists of six turns across three rounds followed by an optional seventh synthesis turn. Synthesis uses the final round number and the same deadline and turn budget as other work. The operator can set lower limits. Each accepted turn preserves its stated disagreements independently of the moderator’s final text. The scenario deliberately returns a synthesis claiming agreement while two earlier disagreements remain recorded.

## Limits and interruptions

The context budget includes the serialized UTF-8 metadata and truncation notice. The fixture keeps a chronological suffix of whole visible messages. A budget below the minimum envelope pauses the room before dispatch. Unknown token counts remain nullable. A reported count of zero stays zero.

The clock advances explicitly. Every turn uses the earlier of the room deadline and its twelve-minute ceiling. A result arriving exactly at the deadline is late. Pause or cancel during dispatch discards a subsequent visible response. Independent tests cover the provider’s authentication, usage, timeout, denial, cancellation, failure and unknown outcomes.

The journal claims each numbered slot before dispatch and commits the visible note with its terminal receipt. A repeated identical completion has no additional effect. A conflicting completion refuses. Losing the response leaves an unresolved claim. Startup recovery records one Unknown and pauses the room for inspection. A terminal operator cancellation remains in effect when recovery settles an ambiguous result. An explicit resume between successful turns keeps the original room start and initial cutoff.

## Integration and evidence

Only the fixture executable is present at this checkpoint. Its local seat labels and note keys are test data. The reviewed C01 types will supply real room and turn identities, strict wire validation, and exact context serialization. C02 must make the claim and completion crash-safe. C04 and C05 must enforce entitlement, deadlines and cancellation against actual processes. C11 owns host composition. The host and engine must enforce the one-active-room lease together. The in-memory journal demonstrates ordering across fresh coordinator instances. Disk durability and cross-process exclusivity require separate verification.

The production C03 service, after C01 lands, must run these expectations against the canonical interfaces and cover concurrent calls and operator-authorized recovery. Debate, LeadSpecialists, paid fallback, external tools and repository writes are outside this pilot. No model account or production entitlement is needed to execute the fixture. [Engine issue #35](https://github.com/saljoki/poe-win/issues/35) · [Rooms epic #32](https://github.com/saljoki/poe-win/issues/32)
