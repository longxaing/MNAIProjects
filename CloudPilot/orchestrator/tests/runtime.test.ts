import assert from "node:assert/strict";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import Database from "better-sqlite3";
import { WorkflowRuntime } from "../src/runtime.js";
import { type ActionResult, type Evidence, type Snapshot } from "../src/protocol.js";
import { WorkflowRegistry, builtins } from "../src/workflows.js";
import { createHarnessServer } from "../src/server.js";
import { END, START, StateGraph } from "@langchain/langgraph";
import { State, actionNode, complete } from "../src/nodes.js";

const identity = { ownerId: "user-1", threadId: "thread-1" };
const result = (turnId: string, evidence: Evidence = {}, extra: Partial<ActionResult> = {}): ActionResult =>
  ({ ok: true, status: "complete", turnId, evidence, repairable: false, ...extra });
const open = async (runtime: WorkflowRuntime, workflowId = "software-factory", overrides = {}) => {
  const response = await runtime.open({ ...identity, runId: "run-1", turnId: "turn-1", workflowId, ...overrides });
  assert.ok("executionId" in response);
  return response;
};
const resume = (runtime: WorkflowRuntime, snapshot: Snapshot, value: ActionResult) => runtime.resume({
  ...identity, executionId: snapshot.executionId, actionId: snapshot.action!.id, result: value,
});
const source = { architectureHash: "architecture-1", projectSlug: "demo", sourceArchiveFileId: "source-1",
  cosmosDatabaseName: "app", cosmosContainerName: "items", healthCheckPath: "/health" };
const packages = { ...source, buildId: "build-1", backendPackageFileId: "backend-1", frontendPackageFileId: "frontend-1",
  desktopScreenshotFileId: "desktop-1", mobileScreenshotFileId: "mobile-1" };

async function implemented(runtime: WorkflowRuntime) {
  let state = await open(runtime);
  assert.equal(state.action?.name, "intake");
  state = await resume(runtime, state, result("turn-1", {}, { status: "replan" }));
  assert.equal(state.action?.name, "architecture");
  state = await resume(runtime, state, result("turn-1", { architectureHash: "architecture-1" }));
  assert.equal(state.action?.name, "architecture_approval");
  state = await resume(runtime, state, result("turn-2", { architectureHash: "architecture-1" }, { status: "approved" }));
  assert.equal(state.action?.name, "implement");
  state = await resume(runtime, state, result("turn-2", source));
  assert.equal(state.action?.handler, "build_test_project");
  return state;
}

async function reviewed(runtime: WorkflowRuntime) {
  let state = await implemented(runtime);
  state = await resume(runtime, state, result("turn-2", packages));
  assert.equal(state.action?.name, "visual_review");
  assert.equal(state.action?.includeScreenshots, true);
  state = await resume(runtime, state, result("turn-2", packages));
  assert.equal(state.action?.handler, "validate_current_build");
  state = await resume(runtime, state, result("turn-2", packages));
  assert.equal(state.action?.name, "ui_approval");
  return state;
}

test("registers independent graphs and routes only new turns, never an active approval", async () => {
  const runtime = new WorkflowRuntime(":memory:");
  try {
    const routing = await runtime.open({ ...identity, runId: "route-run", turnId: "turn-1" });
    assert.ok("needsRouting" in routing);
    assert.deepEqual(routing.workflows.map(item => item.id), ["software-factory", "document", "conversation", "azure-inspection"]);
    const document = await open(runtime, "document");
    assert.ok(document.action?.tools.includes("generate_docx"));
    assert.ok(!document.action?.tools.includes("deploy_azure_project"));
    await resume(runtime, document, result("turn-1"));
    const factory = await open(runtime, "software-factory", { runId: "factory-run" });
    const next = await runtime.open({ ...identity, runId: "next-run", turnId: "turn-2" });
    assert.ok("needsRouting" in next);
    assert.equal(next.activeExecution?.executionId, factory.executionId);
    const conversation = await open(runtime, "conversation", { runId: "chat-run" });
    assert.notEqual(conversation.executionId, factory.executionId);
    assert.deepEqual(conversation.action?.tools, []);
    const choices = await runtime.open({ ...identity, runId: "ambiguous-run", turnId: "turn-3" });
    assert.ok("needsRouting" in choices);
    assert.deepEqual(new Set(choices.activeExecutions.map(item => item.executionId)),
      new Set([factory.executionId, conversation.executionId]));
    assert.equal(choices.activeExecution, undefined);
    const selected = await runtime.open({ ...identity, runId: "ambiguous-run", turnId: "turn-3", executionId: factory.executionId });
    assert.ok("executionId" in selected);
    assert.equal(selected.action?.id, factory.action?.id);
    const another = await open(runtime, "document", { runId: "independent-run", turnId: "turn-4" });
    assert.notEqual(another.executionId, factory.executionId);
  } finally { runtime.close(); }
});

test("two waiting factory approvals can be selected without blocking an independent graph", async () => {
  const runtime = new WorkflowRuntime(":memory:");
  try {
    const waiting: Snapshot[] = [];
    for (const project of ["alpha", "beta"]) {
      let state = await open(runtime, "software-factory", { runId: `${project}-run`, turnId: `${project}-turn` });
      state = await resume(runtime, state, result(`${project}-turn`, {}, { status: "replan" }));
      state = await resume(runtime, state, result(`${project}-turn`, { architectureHash: project }));
      assert.equal(state.action?.name, "architecture_approval");
      waiting.push(state);
    }
    const routing = await runtime.open({ ...identity, runId: "choose-run", turnId: "choose-turn" });
    assert.ok("needsRouting" in routing);
    assert.equal(routing.activeExecutions.length, 2);
    const selected = await runtime.open({ ...identity, runId: "choose-run", turnId: "choose-turn", executionId: waiting[0].executionId });
    assert.ok("executionId" in selected);
    assert.equal(selected.action?.id, waiting[0].action?.id);
    await assert.rejects(resume(runtime, selected, result("alpha-turn", { architectureHash: "alpha" }, { status: "approved" })), /later turn/);
    const advanced = await resume(runtime, selected, result("approve-turn", { architectureHash: "alpha" }, { status: "approved" }));
    assert.equal(advanced.action?.name, "implement");
    const beta = await runtime.open({ ...identity, runId: "inspect-beta", turnId: "inspect-turn", executionId: waiting[1].executionId });
    assert.ok("executionId" in beta);
    assert.equal(beta.action?.id, waiting[1].action?.id);
    assert.equal((await open(runtime, "document", { runId: "new-document", turnId: "document-turn" })).workflowId, "document");
  } finally { runtime.close(); }
});

test("software factory enforces architecture, UI and deployment turn boundaries", async () => {
  const runtime = new WorkflowRuntime(":memory:");
  try {
    let state = await reviewed(runtime);
    assert.deepEqual(state.action?.binding, Object.fromEntries(Object.entries(packages)
      .filter(([key]) => ["architectureHash", "sourceArchiveFileId", "backendPackageFileId", "frontendPackageFileId", "desktopScreenshotFileId", "mobileScreenshotFileId"].includes(key))));
    state = await resume(runtime, state, result("turn-3", packages, { status: "approved" }));
    assert.equal(state.action?.handler, "preview_azure_project");
    assert.deepEqual(state.action?.arguments, { projectSlug: "demo", backendPackageFileId: "backend-1", frontendPackageFileId: "frontend-1",
      cosmosDatabaseName: "app", cosmosContainerName: "items", healthCheckPath: "/health" });
    state = await resume(runtime, state, result("turn-3", { ...packages, deploymentFingerprint: "a".repeat(64) }));
    assert.equal(state.action?.expectedPhrase, "DEPLOY demo");
    state = await resume(runtime, state, result("turn-4", { ...packages, deploymentFingerprint: "a".repeat(64) }, { status: "approved" }));
    assert.equal(state.action?.handler, "deploy_azure_project");
    state = await resume(runtime, state, result("turn-4", packages));
    assert.equal(state.status, "completed");
    assert.equal(state.action, undefined);
  } finally { runtime.close(); }
});

test("durable interrupt survives closing and reopening SQLite; acknowledgement is idempotent", async () => {
  const directory = mkdtempSync(join(tmpdir(), "mnaiwork-graph-"));
  let runtime = new WorkflowRuntime(join(directory, "checkpoints.sqlite"));
  try {
    let initial = await open(runtime);
    initial = await resume(runtime, initial, result("turn-1", {}, { status: "replan" }));
    const response = result("turn-1", { architectureHash: "architecture-1" });
    const approval = await resume(runtime, initial, response);
    runtime.close();
    runtime = new WorkflowRuntime(join(directory, "checkpoints.sqlite"));
    const restored = await runtime.open({ ...identity, runId: "run-2", turnId: "turn-2", executionId: initial.executionId });
    assert.ok("executionId" in restored);
    assert.deepEqual(restored.action, approval.action);
    const duplicate = await resume(runtime, initial, response);
    assert.deepEqual(duplicate.action, approval.action);
    await assert.rejects(resume(runtime, initial, result("turn-1", { architectureHash: "different" })), /different result/);
  } finally { runtime.close(); rmSync(directory, { recursive: true }); }
});

test("rejects stale approvals without poisoning the checkpoint", async () => {
  const runtime = new WorkflowRuntime(":memory:");
  try {
    let state = await open(runtime);
    state = await resume(runtime, state, result("turn-1", {}, { status: "replan" }));
    state = await resume(runtime, state, result("turn-1", { architectureHash: "architecture-1" }));
    await assert.rejects(resume(runtime, state, result("turn-1", { architectureHash: "architecture-1" }, { status: "approved" })), /later turn/);
    await assert.rejects(resume(runtime, state, result("turn-2", { architectureHash: "stale" }, { status: "approved" })), /revision/);
    state = await resume(runtime, state, result("turn-2", { architectureHash: "architecture-1" }, { status: "approved" }));
    assert.equal(state.action?.name, "implement");
  } finally { runtime.close(); }
});

test("same repeated build diagnostic stops automatic repair", async () => {
  const runtime = new WorkflowRuntime(":memory:");
  try {
    let state = await implemented(runtime);
    const failed = result("turn-2", source, { ok: false, repairable: true, failureSignature: "CS0246", error: "Compile failed" });
    state = await resume(runtime, state, failed);
    assert.equal(state.action?.name, "repair");
    state = await resume(runtime, state, result("turn-2", { ...source, sourceArchiveFileId: "source-2" }));
    state = await resume(runtime, state, { ...failed, evidence: { ...source, sourceArchiveFileId: "source-2" } });
    assert.equal(state.action?.name, "repair_input");
    assert.equal(state.action?.expectedPhrase, "CONTINUE REPAIR demo");
  } finally { runtime.close(); }
});

test("source changes revoke old packages, UI approval and deployment fingerprint", async () => {
  const runtime = new WorkflowRuntime(":memory:");
  try {
    let state = await reviewed(runtime);
    state = await resume(runtime, state, result("turn-3", packages, { status: "feedback" }));
    assert.equal(state.action?.name, "implement");
    state = await resume(runtime, state, result("turn-3", { ...packages, sourceArchiveFileId: "source-2", deploymentFingerprint: "old" }));
    assert.equal(state.action?.arguments.sourceArchiveFileId, "source-2");
    assert.equal(state.evidence.backendPackageFileId, undefined);
    assert.equal(state.evidence.deploymentFingerprint, undefined);
  } finally { runtime.close(); }
});

test("owner, conversation, run and graph version remain pinned", async () => {
  const runtime = new WorkflowRuntime(":memory:", new WorkflowRegistry([...builtins,
    { ...builtins[2], version: 3 }]));
  try {
    const state = await open(runtime, "conversation");
    assert.equal(state.workflowVersion, 3);
    await assert.rejects(runtime.open({ ...identity, ownerId: "other-user", runId: "other-run", turnId: "turn-2", executionId: state.executionId }), /not found/);
    await assert.rejects(runtime.open({ ...identity, runId: "run-1", turnId: "turn-2", workflowId: "document" }), /cannot switch/);
    await assert.rejects(runtime.resume({ ...identity, threadId: "other-thread", executionId: state.executionId,
      actionId: state.action!.id, result: result("turn-1") }), /not found/);
    assert.throws(() => new WorkflowRegistry([builtins[0], builtins[0]]), /duplicate/);
  } finally { runtime.close(); }
});

test("implementation-only iteration can reuse an existing approved architecture", async () => {
  const runtime = new WorkflowRuntime(":memory:");
  try {
    let state = await open(runtime);
    state = await resume(runtime, state, result("turn-1", { ...packages, approvedArchitectureHash: "architecture-1" }));
    assert.equal(state.action?.name, "implement");
    assert.equal(state.evidence.backendPackageFileId, undefined);
    state = await resume(runtime, state, result("turn-1", source, { status: "replan" }));
    assert.equal(state.action?.name, "architecture");
  } finally { runtime.close(); }
});

test("independent document flow leaves a factory approval untouched", async () => {
  const runtime = new WorkflowRuntime(":memory:");
  try {
    const factory = await reviewed(runtime);
    const routing = await runtime.open({ ...identity, runId: "doc-run", turnId: "turn-3" });
    assert.ok("needsRouting" in routing);
    assert.equal(routing.activeExecution?.action?.id, factory.action?.id);
    const document = await open(runtime, "document", { runId: "doc-run", turnId: "turn-3" });
    await resume(runtime, document, result("turn-3"));
    const restored = await runtime.open({ ...identity, runId: "resume-run", turnId: "turn-4", executionId: factory.executionId });
    assert.ok("executionId" in restored);
    assert.equal(restored.action?.id, factory.action?.id);
    assert.equal(restored.action?.binding.sourceArchiveFileId, "source-1");
  } finally { runtime.close(); }
});

test("concurrent duplicate opens create only one execution and stale action IDs cannot advance it", async () => {
  const runtime = new WorkflowRuntime(":memory:");
  try {
    const states = await Promise.all(Array.from({ length: 5 }, () => open(runtime, "conversation")));
    assert.equal(new Set(states.map(item => item.executionId)).size, 1);
    assert.equal((runtime.db.prepare("SELECT COUNT(*) AS count FROM workflow_executions").get() as { count: number }).count, 1);
    await assert.rejects(runtime.resume({ ...identity, executionId: states[0].executionId, actionId: "stale",
      result: result("turn-1") }), /stale/);
    const done = await resume(runtime, states[0], result("turn-1"));
    assert.equal(done.status, "completed");
  } finally { runtime.close(); }
});

test("an indeterminate deployment acknowledgement is not an edge that retries deployment", async () => {
  const runtime = new WorkflowRuntime(":memory:");
  try {
    let state = await reviewed(runtime);
    state = await resume(runtime, state, result("turn-3", packages, { status: "approved" }));
    state = await resume(runtime, state, result("turn-3", { ...packages, deploymentFingerprint: "a".repeat(64) }));
    state = await resume(runtime, state, result("turn-4", { ...packages, deploymentFingerprint: "a".repeat(64) }, { status: "approved" }));
    const deployment = state;
    const failed = result("turn-4", packages, { ok: false, error: "Publication failed; inspect actual cloud state." });
    state = await resume(runtime, state, failed);
    assert.equal(state.status, "failed");
    assert.equal(state.action, undefined);
    assert.deepEqual(await resume(runtime, deployment, failed), state);
  } finally { runtime.close(); }
});

test("private runtime refuses inherited external tracing flags", () => {
  const previous = process.env.LANGSMITH_TRACING;
  try {
    process.env.LANGSMITH_TRACING = "true";
    assert.throws(() => new WorkflowRuntime(":memory:"), /tracing must be disabled/);
  } finally {
    if (previous === undefined) delete process.env.LANGSMITH_TRACING;
    else process.env.LANGSMITH_TRACING = previous;
  }
});

test("another registered graph can reuse node names without inheriting software-factory policies", async () => {
  const registry = new WorkflowRegistry([...builtins, {
    id: "diagnosis", version: 1, description: "Explain a diagnostic without changing source.",
    create: saver => new StateGraph(State)
      .addNode("intake", actionNode("intake", { kind: "agent", handler: "model", tools: [] }))
      .addNode("complete", complete).addEdge(START, "intake").addEdge("intake", "complete")
      .addEdge("complete", END).compile({ checkpointer: saver }),
  }]);
  const runtime = new WorkflowRuntime(":memory:", registry);
  try {
    assert.ok(runtime.registry.catalog().some(item => item.id === "diagnosis"));
    let state = await open(runtime, "diagnosis");
    state = await resume(runtime, state, result("turn-1", { diagnosticReference: "report-1" }, { status: "replan" }));
    assert.equal(state.status, "completed");
    assert.equal(state.evidence.diagnosticReference, "report-1");
  } finally { runtime.close(); }
});

test("new versions do not change the version of an existing checkpoint", async () => {
  const directory = mkdtempSync(join(tmpdir(), "mnaiwork-version-"));
  let runtime = new WorkflowRuntime(join(directory, "checkpoints.sqlite"));
  try {
    const original = await open(runtime, "conversation");
    runtime.close();
    runtime = new WorkflowRuntime(join(directory, "checkpoints.sqlite"), new WorkflowRegistry([...builtins, { ...builtins[2], version: 3 }]));
    const restored = await runtime.open({ ...identity, runId: "restore", turnId: "turn-2", executionId: original.executionId });
    assert.ok("executionId" in restored);
    assert.equal(restored.workflowVersion, 2);
    const fresh = await open(runtime, "conversation", { runId: "fresh", turnId: "turn-2" });
    assert.equal(fresh.workflowVersion, 3);
  } finally { runtime.close(); rmSync(directory, { recursive: true }); }
});

test("changed build diagnostic can continue repair and visual rejection never requests UI approval", async () => {
  const runtime = new WorkflowRuntime(":memory:");
  try {
    let state = await implemented(runtime);
    state = await resume(runtime, state, result("turn-2", source, { ok: false, repairable: true, failureSignature: "CS0246" }));
    state = await resume(runtime, state, result("turn-2", { ...source, sourceArchiveFileId: "source-2" }));
    state = await resume(runtime, state, result("turn-2", { ...source, sourceArchiveFileId: "source-2" },
      { ok: false, repairable: true, failureSignature: "UI overflow" }));
    assert.equal(state.action?.name, "repair");
    state = await resume(runtime, state, result("turn-2", { ...source, sourceArchiveFileId: "source-3" }));
    state = await resume(runtime, state, result("turn-2", { ...packages, sourceArchiveFileId: "source-3" }));
    state = await resume(runtime, state, result("turn-2", { ...packages, sourceArchiveFileId: "source-3" }, { status: "revise" }));
    assert.equal(state.action?.name, "repair");
  } finally { runtime.close(); }
});

test("visual needs_input preserves its checkpoint and resumes review, not implementation", async () => {
  const runtime = new WorkflowRuntime(":memory:");
  try {
    let state = await implemented(runtime);
    assert.equal(state.workflowVersion, 2);
    state = await resume(runtime, state, result("turn-2", packages));
    state = await resume(runtime, state, result("turn-2", packages, { status: "needs_input" }));
    assert.equal(state.status, "waiting");
    assert.equal(state.action?.name, "visual_input");
    assert.equal(state.evidence.buildId, "build-1");
    await assert.rejects(resume(runtime, state, result("turn-2", packages, { status: "approved" })), /later turn/);
    state = await resume(runtime, state, result("turn-3", packages, { status: "approved" }));
    assert.equal(state.action?.name, "visual_review");
    assert.equal(state.action?.includeScreenshots, true);
    state = await resume(runtime, state, result("turn-3", packages));
    assert.equal(state.action?.name, "validate_build");
  } finally { runtime.close(); }
});

test("approval-adjacent recovery requests fresh confirmation without replaying the old tool action", async () => {
  const runtime = new WorkflowRuntime(":memory:");
  try {
    let state = await reviewed(runtime);
    state = await resume(runtime, state, result("turn-3", packages, { status: "approved" }));
    const interruptedPreview = state;
    const reconfirm = result("turn-4", {}, { status: "needs_input" });
    state = await resume(runtime, state, reconfirm);
    assert.equal(state.action?.name, "ui_approval");
    assert.equal(state.action?.afterTurnId, "turn-4");
    assert.equal((await resume(runtime, interruptedPreview, reconfirm)).action?.id, state.action?.id);
    state = await resume(runtime, state, result("turn-5", packages, { status: "approved" }));
    assert.equal(state.action?.handler, "preview_azure_project");
    assert.notEqual(state.action?.id, interruptedPreview.action?.id);
    const previewed = { ...packages, deploymentFingerprint: "a".repeat(64) };
    state = await resume(runtime, state, result("turn-5", previewed));
    state = await resume(runtime, state, result("turn-6", previewed, { status: "approved" }));
    state = await resume(runtime, state, result("turn-7", {}, { status: "needs_input" }));
    assert.equal(state.action?.name, "deployment_approval");
    assert.equal(state.action?.expectedPhrase, "DEPLOY demo");
    assert.equal(state.action?.binding.deploymentFingerprint, previewed.deploymentFingerprint);
    state = await resume(runtime, state, result("turn-8", previewed, { status: "approved" }));
    assert.equal(state.action?.name, "deploy");
  } finally { runtime.close(); }
});

test("resuming visual input revalidates architecture, source and the latest build attempt", async () => {
  for (const [actual, expected] of [
    [source, "build"],
    [{ ...source, sourceArchiveFileId: "source-2" }, "build"],
    [{ ...source, architectureHash: "architecture-2" }, "architecture"],
  ] as const) {
    const runtime = new WorkflowRuntime(":memory:");
    try {
      let state = await implemented(runtime);
      state = await resume(runtime, state, result("turn-2", packages));
      state = await resume(runtime, state, result("turn-2", packages, { status: "needs_input" }));
      state = await resume(runtime, state, result("turn-3", actual, { status: "approved" }));
      assert.equal(state.action?.name, expected);
      if (expected === "build") assert.equal(state.action?.arguments.sourceArchiveFileId, actual.sourceArchiveFileId);
    } finally { runtime.close(); }
  }
});

test("existing factory executions remain on the registered v1 behavior", async () => {
  const runtime = new WorkflowRuntime(":memory:", new WorkflowRegistry([builtins[0]]));
  try {
    let state = await implemented(runtime);
    assert.equal(state.workflowVersion, 1);
    state = await resume(runtime, state, result("turn-2", packages));
    state = await resume(runtime, state, result("turn-2", packages, { status: "needs_input" }));
    assert.equal(state.status, "failed");
  } finally { runtime.close(); }
});

test("document input remains active across reopening and resumes the same response node", async () => {
  const directory = mkdtempSync(join(tmpdir(), "mnaiwork-document-input-"));
  let runtime = new WorkflowRuntime(join(directory, "checkpoints.sqlite"));
  try {
    let state = await open(runtime, "document");
    assert.equal(state.workflowVersion, 2);
    state = await resume(runtime, state, result("turn-1", {}, { status: "needs_input" }));
    assert.equal(state.status, "waiting");
    assert.equal(state.action?.name, "input");
    const executionId = state.executionId;
    const pending = state.action!.id;
    runtime.close();
    runtime = new WorkflowRuntime(join(directory, "checkpoints.sqlite"));
    const routing = await runtime.open({ ...identity, runId: "clarification", turnId: "turn-2" });
    assert.ok("needsRouting" in routing);
    assert.equal(routing.activeExecution?.executionId, executionId);
    assert.equal(routing.activeExecution?.action?.id, pending);
    await assert.rejects(resume(runtime, state, result("turn-1", {}, { status: "approved" })), /later turn/);
    state = await resume(runtime, state, result("turn-2", {}, { status: "approved" }));
    assert.equal(state.executionId, executionId);
    assert.equal(state.action?.name, "respond");
    assert.ok(state.action?.tools.includes("generate_docx"));
    state = await resume(runtime, state, result("turn-2"));
    assert.equal(state.status, "completed");
  } finally { runtime.close(); rmSync(directory, { recursive: true }); }
});

test("generic v2 input waits without changing pinned v1 behavior or read-only tools", async () => {
  for (const workflow of ["document", "conversation", "azure-inspection"]) {
    for (const version of [1, 2]) {
      const runtime = new WorkflowRuntime(":memory:", new WorkflowRegistry(builtins.filter(item => item.version <= version)));
      try {
        let state = await open(runtime, workflow);
        assert.equal(state.workflowVersion, version);
        const tools = state.action!.tools;
        state = await resume(runtime, state, result("turn-1", {}, { status: "needs_input" }));
        assert.equal(state.status, version === 1 ? "completed" : "waiting");
        if (version === 2) {
          state = await resume(runtime, state, result("turn-2", {}, { status: "approved" }));
          assert.deepEqual(state.action?.tools, tools);
          assert.ok(!state.action?.tools.includes("deploy_azure_project"));
          if (workflow === "azure-inspection") assert.deepEqual(state.action?.skills, ["software-factory"]);
        }
      } finally { runtime.close(); }
    }
  }
});

test("tool nodes carry nested JSON arguments without stringifying their values", async () => {
  const argumentsValue = { title: "Report", blocks: [{ type: "table", header: ["A"], rows: [["B"]] }],
    options: { enabled: true, count: 2, optional: null } };
  const registry = new WorkflowRegistry([...builtins, {
    id: "structured-tool", version: 1, description: "Generate a structured document.",
    create: saver => new StateGraph(State)
      .addNode("generate", actionNode("generate", { kind: "tool", handler: "generate_docx", arguments: argumentsValue }))
      .addNode("complete", complete).addEdge(START, "generate").addEdge("generate", "complete")
      .addEdge("complete", END).compile({ checkpointer: saver }),
  }]);
  const runtime = new WorkflowRuntime(":memory:", registry);
  try {
    const state = await open(runtime, "structured-tool");
    assert.deepEqual(JSON.parse(JSON.stringify(state.action?.arguments)), argumentsValue);
    assert.equal((await resume(runtime, state, result("turn-1"))).status, "completed");
  } finally { runtime.close(); }
});

test("stale package gates and visual input return directly to architecture when approvedArchitectureHash is missing", async () => {
  for (const gate of ["ui", "deployment"] as const) {
    const runtime = new WorkflowRuntime(":memory:");
    try {
      let state = await reviewed(runtime);
      if (gate === "deployment") {
        state = await resume(runtime, state, result("turn-3", packages, { status: "approved" }));
        state = await resume(runtime, state, result("turn-3", { ...packages, deploymentFingerprint: "a".repeat(64) }));
        assert.equal(state.action?.name, "deployment_approval");
      }
      state = await resume(runtime, state, result("turn-4", { ...packages }, { status: "stale" }));
      assert.equal(state.action?.name, "architecture");
      assert.equal(state.evidence.approvedArchitectureHash, undefined);
    } finally { runtime.close(); }
  }

  const visualRuntime = new WorkflowRuntime(":memory:");
  try {
    let state = await implemented(visualRuntime);
    state = await resume(visualRuntime, state, result("turn-2", packages));
    state = await resume(visualRuntime, state, result("turn-2", packages, { status: "needs_input" }));
    assert.equal(state.action?.name, "visual_input");
    state = await resume(visualRuntime, state, result("turn-3", packages, { status: "stale" }));
    assert.equal(state.action?.name, "architecture");
    assert.equal(state.evidence.approvedArchitectureHash, undefined);
  } finally { visualRuntime.close(); }
});

test("routing summaries do not duplicate large tool payloads and selection preserves the full action", async () => {
  const text = "x".repeat(80_000);
  const registry = new WorkflowRegistry([...builtins, {
    id: "large-tool", version: 1, description: "Generate a large structured document.",
    create: saver => new StateGraph(State)
      .addNode("generate", actionNode("generate", { kind: "tool", handler: "generate_docx", arguments: { text } }))
      .addNode("complete", complete).addEdge(START, "generate").addEdge("generate", "complete")
      .addEdge("complete", END).compile({ checkpointer: saver }),
  }]);
  const runtime = new WorkflowRuntime(":memory:", registry);
  try {
    const initial = await open(runtime, "large-tool");
    const routing = await runtime.open({ ...identity, runId: "route-large", turnId: "turn-2" });
    assert.ok("needsRouting" in routing);
    assert.ok(Buffer.byteLength(JSON.stringify(routing)) < 128 * 1024);
    assert.equal(routing.activeExecution?.action?.id, initial.action?.id);
    const selected = await runtime.open({ ...identity, runId: "route-large", turnId: "turn-2", executionId: initial.executionId });
    assert.ok("executionId" in selected);
    assert.equal(selected.action?.arguments.text, text);
    assert.equal(selected.action?.id, initial.action?.id);
  } finally { runtime.close(); }
});

test("a failed graph definition is quarantined without blocking healthy routing or replaying initialization", async () => {
  for (const diagnostic of ["Invalid graph configuration.", ""]) {
    let attempts = 0;
    const registry = new WorkflowRegistry([...builtins, {
      id: "bad-definition", version: 1, description: "Broken graph for fault isolation.",
      create: () => { attempts++; throw new Error(diagnostic); },
    }]);
    const runtime = new WorkflowRuntime(":memory:", registry);
    try {
      const failed = await open(runtime, "bad-definition");
      assert.equal(failed.status, "failed");
      assert.ok(failed.error);
      if (diagnostic) assert.ok(!failed.error.includes(diagnostic));
      const healthy = await open(runtime, "document", { runId: "healthy-run" });
      const routing = await runtime.open({ ...identity, runId: "route-run", turnId: "turn-2" });
      assert.ok("needsRouting" in routing);
      assert.deepEqual(routing.activeExecutions.map(item => item.executionId), [healthy.executionId]);
      const restored = await runtime.open({ ...identity, executionId: failed.executionId, runId: "restore", turnId: "turn-2" });
      assert.ok("executionId" in restored);
      assert.equal(restored.status, "failed");
      await assert.rejects(runtime.resume({ ...identity, executionId: failed.executionId, actionId: "unknown",
        result: result("turn-2") }), /will not replay/);
      assert.equal(attempts, 1);
      await assert.rejects(runtime.open({ ...identity, ownerId: "other-user", executionId: failed.executionId,
        runId: "foreign", turnId: "turn-2" }), /not found/);
      assert.equal((await open(runtime, "conversation", { runId: "new-flow" })).status, "running");
    } finally { runtime.close(); }
  }
});

test("exhausting the action budget retires only that execution and preserves other pending flows", async () => {
  const registry = new WorkflowRegistry([...builtins, {
    id: "budget-loop", version: 1, description: "Bounded control-budget regression.",
    create: saver => new StateGraph(State).addNode("loop", actionNode("loop", { kind: "agent", handler: "model" }))
      .addEdge(START, "loop").addEdge("loop", "loop").compile({ checkpointer: saver }),
  }]);
  const runtime = new WorkflowRuntime(":memory:", registry);
  try {
    const healthy = await open(runtime, "document");
    let state = await open(runtime, "budget-loop", { runId: "loop-run" });
    for (let step = 0; step < 1000; step++) state = await resume(runtime, state, result("turn-1"));
    assert.equal(state.status, "failed");
    assert.match(state.error!, /action budget exhausted/);
    const routing = await runtime.open({ ...identity, runId: "route-after-budget", turnId: "turn-2" });
    assert.ok("needsRouting" in routing);
    assert.equal(routing.activeExecution?.executionId, healthy.executionId);
    assert.equal(routing.activeExecution?.action?.id, healthy.action?.id);
    const selected = await runtime.open({ ...identity, executionId: state.executionId, runId: "failed-selection", turnId: "turn-2" });
    assert.ok("executionId" in selected);
    assert.equal(selected.status, "failed");
  } finally { runtime.close(); }
});

test("quarantine survives reopening and migrates the existing execution metadata schema", async () => {
  const directory = mkdtempSync(join(tmpdir(), "mnaiwork-quarantine-"));
  const path = join(directory, "checkpoints.sqlite");
  const legacy = new Database(path);
  legacy.exec(`CREATE TABLE workflow_executions(id TEXT PRIMARY KEY, owner TEXT NOT NULL, thread TEXT NOT NULL,
    workflow TEXT NOT NULL, version INTEGER NOT NULL, initial_turn TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'active', created INTEGER NOT NULL)`);
  legacy.close();
  let runtime = new WorkflowRuntime(path, new WorkflowRegistry([...builtins, {
    id: "broken", version: 1, description: "Faulty graph.", create: () => { throw new Error("Retained diagnostic."); },
  }]));
  try {
    const failed = await open(runtime, "broken");
    assert.equal(failed.status, "failed");
    runtime.close();
    runtime = new WorkflowRuntime(path);
    const restored = await runtime.open({ ...identity, executionId: failed.executionId, runId: "restore", turnId: "turn-2" });
    assert.ok("executionId" in restored);
    assert.equal(restored.status, "failed");
    assert.equal(restored.error, failed.error);
    assert.equal((await open(runtime, "document", { runId: "healthy-after-reopen" })).status, "running");
  } finally { runtime.close(); rmSync(directory, { recursive: true }); }
});

test("HTTP service authenticates before parsing and validates payload and workflow allowlists", async () => {
  const runtime = new WorkflowRuntime(":memory:");
  const key = "local-test-key-not-a-secret-123456789";
  const server = createHarnessServer(runtime, key);
  await new Promise<void>(resolve => server.listen(0, "127.0.0.1", resolve));
  const address = server.address();
  assert.ok(address && typeof address !== "string");
  const url = `http://127.0.0.1:${address.port}`;
  try {
    assert.equal((await fetch(`${url}/health`)).status, 200);
    assert.equal((await fetch(`${url}/v1/workflows`)).status, 401);
    const headers = { Authorization: `Bearer ${key}`, "Content-Type": "application/json" };
    const post = (body: unknown) => fetch(`${url}/v1/open`, { method: "POST", headers, body: JSON.stringify(body) });
    assert.equal((await post({ ...identity, runId: "run-1", turnId: "turn-1", workflowId: "not-registered" })).status, 400);
    assert.equal((await post({ ...identity, runId: "run-1", turnId: "turn-1", unexpected: true })).status, 400);
    const response = await post({ ...identity, runId: "run-1", turnId: "turn-1", workflowId: "document" });
    assert.equal(response.status, 200);
    assert.equal((await response.json()).action.kind, "agent");
    assert.equal((await fetch(`${url}/v1/open`, { method: "POST", headers, body: "{" })).status, 400);
    assert.equal((await fetch(`${url}/v1/open`, { method: "POST", headers, body: " ".repeat(65 * 1024) })).status, 413);
  } finally {
    await new Promise<void>((resolve, reject) => server.close(error => error ? reject(error) : resolve()));
    runtime.close();
  }
});
