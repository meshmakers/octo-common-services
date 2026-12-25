---
description: Measured replica sharing, dispatch overhead, redelivery and claim write cost of CK methods, with repeat commands.
background: true
---

# CK method dispatch: replica sharing and dispatch overhead

What is proven, how to repeat it, and the numbers. All tests run against a **private RabbitMQ container** (Testcontainers,
`rabbitmq:3-management`, started per test run) and several handler hosts inside one test process; every host has its own
service provider, event hub bus and handler instance id (`CkMethodResponse.HandlerInstanceId`).

## Replica sharing

All replicas of a service register the same command endpoint `CkMethodQueueNames.For(methodId)`: one durable, auto-delete,
**non-exclusive** queue; RabbitMQ delivers each message to exactly one of the competing consumers. The dispatcher sends to the
stable exchange `{prefix}-{queue}::send`, so it neither knows nor cares how many replicas exist.

Tests (`tests/Methods.IntegrationTests/CkMethodReplicaSharingBusTests.cs`):

| Test | Proves |
|------|--------|
| `Replicas_ShareOneQueue_...` (2 replicas / 1000 calls, 3 replicas / 3000 calls) | every caller gets one envelope; every invocation id executed exactly once; the envelope's `HandlerInstanceId` adds up to the replicas' own counters; each replica handled at least 30 % (2 replicas) / 20 % (3 replicas) of the calls |
| `ReplicaStoppedMidBurst_...` | one of three replicas is stopped gracefully while 1500 calls are in flight: no call lost, none executed twice, every failure (if any) is `METHOD_TIMEOUT` or `METHOD_OUTCOME_UNKNOWN`, the stopped replica takes no further call, a follow-up burst succeeds on the remaining two |
| `LastReplicaStopped_...` | no replica left: new calls fail fast with `METHOD_HANDLER_NOT_AVAILABLE`; a new replica is served again |

Every bus test sends its first call only once the gateway's handler registry lists all the replicas it started
(`HandlerReadiness.WaitForLiveHandlersAsync`, at most 30 s), so a test starts from a known registry state and does not race the
replicas' answers to the gateway's discovery request. A failed call prints its error code with its parameters (`reason=...`) and
the registry entries (`source`, `withdrawn`, `expires`, `noQueueBound`). A fast `METHOD_HANDLER_NOT_AVAILABLE` / `no-live-handler`
while replicas run means the registry held only withdrawn or expired entries; `noQueueBound=True` means a send was returned by the
broker and the dispatcher expired every entry until the next announcement (see the **Registry** entry in `docs/method-dispatcher.md`).

Observed (Apple M4 Pro): 2 replicas `[497, 503]` of 1000, 3 replicas `[1000, 1000, 1000]` of 3000 (RabbitMQ round-robin with a 2 ms
handler). With the replica stopped at call 300 of 1500 the burst ended without a single failure: a graceful stop lets the
consumer finish what it received; in a quiet moment the broker redelivers nothing (with steady traffic about 0.03 flagged deliveries per stop, see "Graceful stop: mechanism, rate, options"). `METHOD_TIMEOUT` / `METHOD_OUTCOME_UNKNOWN` appear for a
hard loss of the instance (see `CkMethodDispatcherBusTests.BrokerRedelivery_...`) and, rarely, for a graceful stop.

### A queue that already exists with different arguments (rolling update)

If an older build declared the method queue with other arguments than the new build, the broker answers `PRECONDITION_FAILED`
and the new replica cannot attach. Behaviour (`CkMethodQueueArgumentsBusTests`):

- The new replica does **not** take the queue over, delete it or announce itself. Its start fails after `Methods:EndpointReadyTimeout`
  (30 s) with a `TimeoutException` that names the queue and the likely cause (the message did not name it before).
- The old queue and the old replicas are untouched and keep serving; callers see no failure. In Kubernetes the new pod does not become
  ready, so the rollout stalls on the old pods instead of causing an outage (restart loop of the new pod until the rollout is fixed).
- As soon as the old queue is gone (last old replica stopped, auto-delete) the new build starts and serves.
- **Rule for changes:** never change the arguments of an existing shared method queue in place. A change of the queue arguments needs a
  new queue name (new topology version in `CkMethodQueueNames`) so that both builds can run side by side.

## Dispatch overhead

`DispatchOverhead_WithANoOpHandler_StaysWithinTheBudget` (category `Performance`): a no-op handler, so the dispatcher round trip
(resolve declaring element, pipeline, mandatory publish, queue, handler host, response) **is** the overhead. 300 warm-up calls, then
3000 sequential calls, once with 1 and once with 3 replicas; p50/p95/p99 go to the test output.

- Default (CI, shared agents): asserts p95 below **250 ms**, a deliberately generous bound against noise.
- `OCTO_METHOD_PERF_STRICT=1`: asserts the story's target, p95 below **20 ms**.

### Results (2026-10-18)

Setup: Apple M4 Pro (14 cores, 64 GB), macOS, Docker 29.8 (linux/arm64) with `rabbitmq:3-management` (single node, default
settings, publisher confirms on), .NET 10.0.12, DebugL. Gateway, handlers and broker on the same machine (loopback), so the
network share is minimal. Three runs of each case:

| Replicas | p50 (ms) | p95 (ms) | p99 (ms) | max (ms) |
|----------|----------|----------|----------|----------|
| 1 | 0.53 - 0.54 | 0.70 - 0.79 | 1.12 - 1.20 | 2.7 - 5.6 |
| 3 | 0.66 - 0.70 | 0.83 - 1.11 | 1.46 - 1.83 | 2.6 - 18.7 |

p95 is about 1 ms, i.e. about 20 times below the 20 ms target. Latency is the same with one or three replicas: sharing costs nothing
measurable. The figures are a local-loopback lower bound; a cluster adds network round trips to the broker (two hops) and the
response exchange, and handler time on top.

### Repeat

```bash
export OCTO_METHOD_PERF_STRICT=1   # optional: assert the 20 ms target
dotnet test tests/Methods.IntegrationTests/Methods.IntegrationTests.csproj -c DebugL \
  --filter "Category=Performance" --logger "console;verbosity=detailed"
# replica tests
dotnet test tests/Methods.IntegrationTests/Methods.IntegrationTests.csproj -c DebugL \
  --filter "FullyQualifiedName~ReplicaSharing|FullyQualifiedName~QueueArguments" --logger "console;verbosity=detailed"
```

Needs Docker. Close other heavy processes for the strict run. Not covered: the identity service as a real replica set (no method
handler there yet, F4.2; re-run when the first identity handler exists), long-running soak, and cross-node broker clusters.

## Idempotency store latency

A call with an idempotency key adds two writes to the dispatch path: claim (insert) and completion (update) in the tenant database
(`MethodIdempotency`, asset-repo `MongoMethodIdempotencyStore`). Unkeyed calls are not affected. Measured on a single-node replica
set in a container with majority write concern: claim p50 3.4 ms / p95 6.0 ms, completion p50 3.8 ms / p95 7.0 ms, **claim + complete
p50 7.5 ms / p95 12.0 ms**. Method, repeat command and the full table are kept with the store's tests in
octo-asset-repo-services. The 20 ms dispatch budget above is for the unkeyed path; test-2 numbers follow at the Phase 3 gate.

## Measurements: redelivery under forced failure and claim write cost

Numbers behind OD-3 option A (handler host refuses a flagged redelivery, caller gets `METHOD_OUTCOME_UNKNOWN`) and the trigger for option
B' (handler-side claim for keyed calls), instead of derived ones. Also the baseline for the idempotency store.

Project `tests/Methods.Measurements` (+ `tests/Methods.Measurements.Worker`, the replica that is hard-killed). It is **not part of the
default run**: the CI test step takes `**/*Tests.csproj` and the project name does not match; every test is additionally skipped unless
`OCTO_METHOD_MEASURE=1`, so a plain `dotnet test` of the solution reports skips and starts no container. Private Testcontainers only
(`rabbitmq:3-management`, `mongo:8.0.15` single-node replica set), removed after the run; no shared stack, no test-2.

### Repeat

```bash
dotnet build Octo.Common.Services.sln -c DebugL            # builds the worker the hard-kill scenario starts as a child process
export OCTO_METHOD_MEASURE=1
export OCTO_METHOD_MEASURE_ROUNDS=10                       # optional, default 10 rounds of 300 calls per scenario
export OCTO_METHOD_MEASURE_JITTER=1                        # optional: handler time 0.5 to 1.5 x 400 ms (steady arrivals, see "Graceful stop")
dotnet test tests/Methods.Measurements/Methods.Measurements.csproj -c DebugL --no-build \
  --logger "console;verbosity=detailed"                    # needs Docker; about 5 minutes; lines "RESULT ..." and "MEASURE ..."
# one part only: --filter "FullyQualifiedName~RedeliveryMeasurementTests"  or  "FullyQualifiedName~ClaimWriteBenchmarkTests"
```

### Method

**Forced failure** (`RedeliveryMeasurementTests`). Two handler replicas of one service share the method queue behind one dispatcher
(gateway host). Per round 300 calls with 32 in flight; the handler records its execution on entry (so a kill during its 400 ms of work
still counts) and then works 400 ms. After the 10th completed call one failure is forced:

| Scenario | How the failure is forced |
|----------|---------------------------|
| `ConnectionClose` | `rabbitmqctl close_connection` on the consumer connection that holds the most unacknowledged messages (a lost connection) |
| `HardKill` | `SIGKILL` of the replica, which runs as a child process of the test (`Process.Kill` on the handle the test created): no close, no ack |
| `GracefulStop` | the replica is stopped through the host shutdown (heartbeat down, withdraw, endpoints removed, bus stopped) |

10 rounds per scenario, each with fresh hosts and a fresh instance prefix: **3000 invocations per scenario**, one forced failure per
round. Per invocation id the test counts how often the handler body ran. An id that ran twice is a duplicate the broker did **not**
flag (the flag makes a host refuse the delivery without running the handler). Two runs on different instances are the *unrecognized
cross-instance duplicate*: `ck.method.duplicate_refused` counts only recognized duplicates (a `seen_id` refusal needs the same
instance) and can never show it, so this measurement is the only evidence for it. The library's own count comes from a `MeterListener` on
`ck.method.duplicate_refused` (reason `broker_flag` / `seen_id`); the broker's own `redeliver` counter (management API) is the independent
witness.

**Claim write** (`ClaimWriteBenchmarkTests`). Document, unique `_id` (SHA-256 hex), TTL index and filters mirror
`MongoMethodIdempotencyStore` (octo-asset-repo-services): claim = `InsertOne` with unique `_id`, completion = `UpdateOne` conditional on
`_id`, `firstInvocationId`, `state = 0` and `expiresAt > now`, with a 700 byte response. Write concern `majority`, raw MongoDB driver
(no engine, no authentication) against the container on loopback, 500 warm-up calls and 5000 measured calls (sequential), then 5000 with 8
and with 32 calls in flight.

### Results (2026-10-30)

Setup: Apple M4 Pro (14 cores, 64 GB), macOS 27.0.1, Docker 29.8.0 (linux/arm64, VM with 14 CPUs), `rabbitmq:3-management` = RabbitMQ
3.13.7, `mongo:8.0.15` (single-node replica set, `w: majority`), MongoDB.Driver 3.11.1, .NET 10.0.13 (SDK 10.0.402), DebugL, commit of
this change on top of `45b82d0`. Gateway, handlers and containers on one machine (loopback). Other containers of other sessions were
running on the same Docker VM, so treat single figures as noisy (the previous measurement of this page had a quiet machine).

**Forced failure, 2 replicas** (3000 invocations and 10 forced failures per scenario):

| Scenario | Invocations | Executions (handler ran) | Flagged redeliveries (refused, not run) | Broker `redeliver` counter | Unflagged duplicates | of which cross-instance, unrecognized | `seen_id` refusals |
|----------|-------------|--------------------------|-----------------------------------------|----------------------------|----------------------|---------------------------------------|--------------------|
| Connection close | 3000 | 3000 | 160 (16 per failure) | 160 | **0** | **0** | 0 |
| Hard kill | 3000 | 3000 | 240 (24 per failure) | 240 | **0** | **0** | 0 |
| Graceful stop | 3000 | 2971 | 29 (2.9 per failure) | 29 | **0** | **0** | 0 |

What the caller saw: connection close 2840 success + 160 `METHOD_OUTCOME_UNKNOWN`; hard kill 2760 + 240; graceful stop 2971 + 29; no
`METHOD_TIMEOUT`, no other error, every call answered. Of the refused deliveries, 160 / 240 had **already run** on the replica that lost
its connection (the caller is told "unknown", the effect happened once: this is the at-most-once price of option A), whereas the 29 of the
graceful stop had **never run** (the stopping replica had received them and handed them back before starting them; the caller is told
"unknown" for a call that did not execute).

Reading:

- Every redelivery the broker produced was flagged, and every flagged delivery was refused: flagged refusals equal the broker's own
  `redeliver` counter in all three scenarios. **No invocation ran twice, on the same or on another instance**: 0 unflagged duplicates in
  9000 invocations and 30 forced failures (429 redeliveries). With zero events observed the 95 % upper bound of the unflagged rate is about
  3 / 9000 = 0.03 % of the invocations in these scenarios. B' is **not** triggered by this measurement.
- The graceful stop is **not** free of redeliveries when calls are in flight: the earlier statement "a graceful stop redelivers nothing"
  (Replica sharing above) holds for a stop in a quiet moment; with 32 calls in flight about 3 deliveries per stop come back flagged and
  were refused without having run. They show as `METHOD_OUTCOME_UNKNOWN` to the caller although the handler never ran, and as
  `ck.method.duplicate_refused{reason=broker_flag}`. Not a correctness problem of option A (nothing ran twice); it is a rate to know for
  rolling updates.
- Not produced by this measurement, because the broker cannot produce them: a caller that re-sends the same invocation id (the dispatcher
  never does) and a consumer that acknowledges late after the broker's consumer timeout. Both are pinned by targeted tests (below).

### Duplicate cases a broker cannot produce

Simulated deliveries instead of forced failures. Unit level: `CkMethodBusConsumerTests` (two handler hosts, delivery info set by the test);
bus level against a private RabbitMQ: `CkMethodDispatcherBusTests.DuplicateCases.cs`. The behaviour matches the duplicate table of
`methodConsistency.md` ("Limits: what is not detected"):

| Case | Behaviour pinned by the test |
|------|------------------------------|
| Same invocation id sent twice to **one** instance, no broker flag | the first call runs; the second is refused by the same instance (`seen_id`), caller gets `METHOD_OUTCOME_UNKNOWN`, handler ran once |
| Same invocation id sent twice, **two** instances share the queue, no flag | each instance runs it once (the memory of seen ids is per instance): **not recognized**, the documented limit; nothing in the platform produces it (the gateway creates a new id per call) |
| Same invocation id, first delivery plain, second flagged redelivered, on the other instance | refused (`broker_flag`), handler of the second instance did not run |
| Handler holds the delivery beyond the broker's `consumer_timeout` (bus test: 5 s broker timeout, call timeout 5 min) | the broker closes the channel and requeues the delivery **flagged**; the other instance refuses it, caller gets `METHOD_OUTCOME_UNKNOWN` after about one minute (the broker checks the timeout once a minute) while the first execution is still running; its late completion changes nothing, the handler ran once. The instance that lost its channel took **no further call** in the test (20 follow-up calls all went to the other instance): restart such a replica |

The bus test starts its own broker container with `RABBITMQ_SERVER_ADDITIONAL_ERL_ARGS="-rabbit consumer_timeout 5000"`
(`RabbitMqFixture.StartBrokerWithConsumerTimeoutAsync`) and takes about one minute.

### Graceful stop: mechanism, rate, options

**Mechanism** (MassTransit 8.5.10, read from the library; the timeline of one round confirmed it). **Measured before AB#11755:** the handler endpoints now run on the event hub's own `CommandConsumerHost` (RabbitMQ.Client), so the library mechanism below is history and the rate numbers are not re-measured on it. A graceful stop of a handler host
withdraws the instance, then stops the method endpoint. MassTransit marks the consumer as stopping (`IsStopping`) and only then sends
`basic.cancel` to the broker. A delivery that the broker had already pushed to that consumer when the flag was set is neither started nor
acknowledged: the consumer ignores it. It stays unacknowledged until the channel closes, and the broker then requeues it **flagged as
redelivered**. Another replica receives it, refuses it as a possible duplicate (`broker_flag`) and the caller sees `METHOD_OUTCOME_UNKNOWN`,
although the call never ran. The window is the round trip of `basic.cancel`; calls that already run are finished normally and
acknowledged. The handler code never sees these deliveries, so nothing in `src/Methods` can start, answer or mark them.

**Rate depends on how arrivals are spread.** The scenario of the table above lets 32 caller threads re-send at the same moment (every
call takes exactly 400 ms), and the stop is triggered by the tenth completion, i.e. at the instant a new batch of 32 arrives:

| Handler time | Stops | Invocations | Flagged, never ran | Per stop | Unflagged duplicates |
|--------------|-------|-------------|--------------------|----------|----------------------|
| 400 ms fixed (lock-step batches, worst case) | 10 | 3000 | 29 | 2.9 | 0 |
| 200-600 ms random (`OCTO_METHOD_MEASURE_JITTER=1`, steady arrivals of about 80 calls/s) | 30 | 9000 | 1 | 0.03 | 0 |

With steady traffic the expected number is the arrival rate of the stopping replica times the round trip of `basic.cancel`, a few
thousandths to a few hundredths per stop at the measured rate; it grows with bursts that coincide with the stop.

**Product decision: accept the residual, keep OD-3 option A.** The call that never ran is answered `METHOD_OUTCOME_UNKNOWN`, the
safe answer (nothing runs twice). No runtime change was made, because every variant that stays inside the handler host is worse or
unsafe:

- *Drain design* (tried and measured, not merged): from the start of the stop the host refuses new deliveries with
  `METHOD_HANDLER_NOT_AVAILABLE` (reason `handler-stopping`, nothing ran, retry-safe), waits for the running calls, then stops the
  endpoint. Refusing recycles the prefetch slots, so the replica keeps receiving its share of the traffic for the whole drain: lock-step
  scenario 196 never-run calls per 3000 (147 as `METHOD_HANDLER_NOT_AVAILABLE`, 49 still flagged) instead of 29.
- *Mark the delivery as not started*: the flag is the broker's, a consumer cannot remove it, and the replica that receives it cannot know
  who held it before (a graceful stop, a lost connection, a killed process). Treating a flagged delivery as fresh without that knowledge
  would run a call twice after a lost connection.

**Options for zero** (not part of this story): (1) a cancel-first stop in `octo-distributedEventHub`: cancel the consumer, wait for the
broker's cancel-ok, only then let the library ignore late deliveries; the MassTransit public API has no such pause, so it means a
transport change. (2) Option B' (handler-side claim for keyed calls, see above): a flagged delivery without a claim never started and may
run; costs one claim write per keyed call (measured below) and lives in the idempotency store of octo-asset-repo-services.

**Claim write, majority write concern** (single-node replica set, loopback):

| Operation | Calls in flight | p50 | p95 | p99 |
|-----------|-----------------|-----|-----|-----|
| Claim: unique insert | 1 | 0.45 ms | 0.82 ms | 1.57 ms |
| Completion: conditional update | 1 | 0.92 ms | 1.78 ms | 2.16 ms |
| **Claim + complete** | 1 | **1.52 ms** | **2.31 ms** | 3.41 ms |
| Losing claim (duplicate key) | 1 | 0.27 ms | 0.38 ms | 0.51 ms |
| Claim: unique insert | 8 | 1.14 ms | 3.70 ms | 4.92 ms |
| Completion: conditional update | 8 | 1.34 ms | 3.82 ms | 5.14 ms |
| **Claim + complete** | 8 | **2.68 ms** | **5.84 ms** | 6.74 ms |
| Claim: unique insert | 32 | 2.72 ms | 4.86 ms | 16.19 ms |
| Completion: conditional update | 32 | 2.86 ms | 4.95 ms | 10.45 ms |
| **Claim + complete** | 32 | **5.74 ms** | **9.15 ms** | 23.61 ms |

Throughput of claim + complete on one node: about 2600 per second with 8 and 4900 per second with 32 in flight. These are the cost of
the two writes on the driver level; the store in octo-asset-repo-services adds its own overhead (tenant database lookup, admin client,
timeouts), which is why its figures (claim + complete p50 7.5 ms / p95 12 ms) are higher. A replica
set across nodes adds the majority acknowledgement round trip (network); test-2 numbers follow at the Phase 3 gate.

### Replica sharing and dispatch overhead

Tests `tests/Methods.IntegrationTests/CkMethodReplicaSharingBusTests.cs` and `CkMethodQueueArgumentsBusTests.cs`; report with numbers,
setup and the repeat command: `docs/method-performance.md`. Replicas of one service share the one non-exclusive method queue (each call
executed exactly once, spread proven for 2 and 3 replicas; a gracefully stopped replica loses no call). The latency test (category
`Performance`, no-op handler, sequential) asserts p95 < 250 ms by default and p95 < 20 ms with `OCTO_METHOD_PERF_STRICT=1`; measured p95
is about 1 ms (1 or 3 replicas, Apple M4 Pro, loopback). A shared method queue must never change its arguments in place (the new build
would fail its start with `PRECONDITION_FAILED` behind an `EndpointReadyTimeout` `TimeoutException`; the old replicas keep serving): a
change needs a new queue name.

### Measurements: redelivery and claim write cost

`tests/Methods.Measurements` (+ `Methods.Measurements.Worker`, a handler replica as a child process for the hard-kill scenario) measures how
often the broker flags a redelivery under forced failure (connection close, hard kill, graceful stop; 2 replicas) and what a claim insert /
conditional update costs on a private single-node MongoDB replica set. **Not part of the default run**: the CI glob is `**/*Tests.csproj`
and the project is not named `*Tests`; each test also skips unless `OCTO_METHOD_MEASURE=1`. One command (Docker, about 5 minutes):
`OCTO_METHOD_MEASURE=1 dotnet test tests/Methods.Measurements/Methods.Measurements.csproj -c DebugL --logger "console;verbosity=detailed"`
(build the solution first so the worker exists). Results, method and the B' reading (no unflagged duplicate observed): `docs/method-performance.md`,
"Measurements". `Methods.csproj` lists the two projects under `InternalsVisibleTo` (they start real handler hosts).
