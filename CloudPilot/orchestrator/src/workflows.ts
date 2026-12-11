import { END, START, StateGraph, type BaseCheckpointSaver, type Command } from "@langchain/langgraph";
import type { RunnableConfig } from "@langchain/core/runnables";
import type { Action, ActionResult } from "./protocol.js";
import { State, actionNode, binding, complete, fail, type WorkflowState } from "./nodes.js";
import { ProtocolError } from "./protocol.js";

const fileTools = ["list_my_files", "read_my_file", "read_attachment"];
const sourceTools = [...fileTools, "get_deployment_profile", "create_project_workspace",
  "read_project_workspace", "update_project_workspace"];
const agent = (instructions: string, tools = sourceTools, replyPolicy: Action["replyPolicy"] = "reply") => ({
  kind: "agent" as const, handler: "model", skills: ["software-factory"], tools, instructions, replyPolicy,
});
const packageKeys = ["architectureHash", "sourceArchiveFileId", "backendPackageFileId", "frontendPackageFileId",
  "desktopScreenshotFileId", "mobileScreenshotFileId"];
const deploymentArguments = (state: WorkflowState) => binding(state,
  ["projectSlug", "backendPackageFileId", "frontendPackageFileId", "cosmosDatabaseName", "cosmosContainerName", "healthCheckPath"]);
const success = (state: WorkflowState) => state.result.ok ? "complete" : "failed";

const factoryNode: typeof actionNode = (name, spec) => actionNode(name, spec, (state, result, action) => {
  const evidence = { ...state.evidence };
  const buildFields = ["buildId", "buildReportFileId", "backendPackageFileId", "frontendPackageFileId",
    "desktopScreenshotFileId", "mobileScreenshotFileId", "deploymentFingerprint", "approvedUiSource", "approvedDeploymentFingerprint"];
  const sourceChanged = result.evidence.sourceArchiveFileId !== undefined
    && result.evidence.sourceArchiveFileId !== evidence.sourceArchiveFileId;
  const architectureChanged = result.evidence.architectureHash !== undefined
    && result.evidence.architectureHash !== evidence.architectureHash;
  if (sourceChanged || architectureChanged || action.handler === "build_test_project") {
    for (const key of buildFields) delete evidence[key];
    if (architectureChanged) delete evidence.approvedArchitectureHash;
  }
  Object.assign(evidence, result.evidence);
  if ((sourceChanged || architectureChanged) && action.handler !== "build_test_project")
    for (const key of buildFields) delete evidence[key];
  if (action.kind === "approval" && result.status === "approved") {
    if (action.handler === "architecture") evidence.approvedArchitectureHash = evidence.architectureHash;
    if (action.handler === "ui") evidence.approvedUiSource = evidence.sourceArchiveFileId;
    if (action.handler === "deployment") evidence.approvedDeploymentFingerprint = evidence.deploymentFingerprint;
  }
  if (result.status === "replan"
    || result.status === "stale" && result.evidence.architectureHash !== undefined && result.evidence.approvedArchitectureHash === undefined)
    delete evidence.approvedArchitectureHash;
  const failed = !result.ok;
  const signature = result.failureSignature ?? result.error ?? "build failed";
  return {
    evidence: action.name === "intake" && result.status === "replan" ? {} : evidence,
    ...(action.handler === "build_test_project" ? {
      failureSignature: failed ? signature : "",
      repeatedFailures: failed ? state.failureSignature === signature ? state.repeatedFailures + 1 : 1 : 0,
    } : {}),
  };
});

export function softwareFactory(checkpointer: BaseCheckpointSaver, recoverable = true) {
  return new StateGraph(State)
    .addNode("intake", factoryNode("intake", agent(
      "Assess this software request without changing source. Return replan for a new application or any "
      + "change to requirements, workflow, API/data contracts, identity or topology. Return complete only "
      + "for implementation-only iteration within an existing approved architecture. The server validates "
      + "that approval; do not request approvals yourself.", [...fileTools, "get_deployment_profile", "read_project_workspace"], "internal")))
    .addNode("architecture", factoryNode("architecture", agent(
      "First summarize flows/API, data model, identity and tradeoffs, then show a compact Mermaid diagram (~6-12 nodes, prefer flowchart TD). "
      + "Do not implement, build, or deploy. Return needs_input for missing requirements. "
      + "The server, not this reply, requests exact approval.", [...fileTools, "get_deployment_profile", "read_project_workspace"], "architecture")))
    .addNode("requirements_input", factoryNode("requirements_input", {
      kind: "approval", handler: "input", instructions: "Provide the requested requirements to continue.",
    }))
    .addNode("architecture_approval", factoryNode("architecture_approval", state => ({
      kind: "approval", handler: "architecture", expectedPhrase: "APPROVE ARCHITECTURE",
      binding: binding(state, ["architectureHash"]),
    })))
    .addNode("implement", factoryNode("implement", agent(
      "Implement the approved architecture against the latest source revision. Batch coherent file changes. "
      + "If the request changes an architectural surface, return replan BEFORE editing source. "
      + "Do not redraw architecture or request approvals. Build/test is a separate server node: do not call it "
      + "and do not claim tests passed. Finish this stage once source is saved. Return needs_input only if blocked on the user.", sourceTools, "source")))
    .addNode("implementation_input", factoryNode("implementation_input", {
      kind: "approval", handler: "input", instructions: "Provide the requested information to continue implementation.",
    }))
    .addNode("build", factoryNode("build", state => ({
      kind: "tool", handler: "build_test_project", skills: ["software-factory"],
      arguments: binding(state, ["projectSlug", "sourceArchiveFileId"]),
    })))
    .addNode("repair", factoryNode("repair", agent(
      "Repair or refine the latest source using persisted build diagnostics or visual-review feedback. "
      + "Return replan before any edit that changes the approved architecture. "
      + "Read implicated product/test files together and save one coherent source revision. "
      + "Preserve the approved architecture, valid tests and styling. The server runs the next build.", sourceTools, "source")))
    .addNode("repair_input", factoryNode("repair_input", state => ({
      kind: "approval", handler: "repair", expectedPhrase: `CONTINUE REPAIR ${state.evidence.projectSlug}`,
      instructions: "Automatic repair stopped. Review the real diagnostic before continuing.",
    })))
    .addNode("visual_review", factoryNode("visual_review", {
      ...agent("Review the actual desktop/mobile images supplied by the server. Report concrete visible findings. "
        + "Return revise if source changes are necessary, complete only if the UI is ready for human review, "
        + "or needs_input if visual review is unavailable. Do not claim deployment or request approval.",
      [...fileTools, "read_project_workspace"]), includeScreenshots: true,
    }))
    .addNode("visual_input", factoryNode("visual_input", {
      kind: "approval", handler: "input", instructions: "Provide the requested information, or continue visual review with a fresh model budget.",
    }))
    .addNode("validate_build", factoryNode("validate_build", { kind: "method", handler: "validate_current_build" }))
    .addNode("ui_approval", factoryNode("ui_approval", state => ({
      kind: "approval", handler: "ui", expectedPhrase: "APPROVE UI", binding: binding(state, packageKeys),
    })))
    .addNode("preview", factoryNode("preview", state => ({
      kind: "tool", handler: "preview_azure_project", skills: ["software-factory"], arguments: deploymentArguments(state),
    })))
    .addNode("deployment_approval", factoryNode("deployment_approval", state => ({
      kind: "approval", handler: "deployment", expectedPhrase: `DEPLOY ${state.evidence.projectSlug}`,
      binding: binding(state, [...packageKeys, "deploymentFingerprint"]),
    })))
    .addNode("deploy", factoryNode("deploy", state => ({
      kind: "tool", handler: "deploy_azure_project", skills: ["software-factory"], arguments: deploymentArguments(state),
    })))
    .addNode("complete", complete).addNode("failed", fail)
    .addEdge(START, "intake")
    .addConditionalEdges("intake", state => !state.result.ok ? "failed"
      : state.result.status === "needs_input" ? "requirements_input"
      : state.result.status !== "replan" && state.evidence.approvedArchitectureHash
        && state.evidence.approvedArchitectureHash === state.evidence.architectureHash
        && state.evidence.sourceArchiveFileId ? "implement" : "architecture")
    .addConditionalEdges("architecture", state => !state.result.ok ? "failed"
      : state.result.status === "needs_input" || !state.evidence.architectureHash ? "requirements_input" : "architecture_approval")
    .addEdge("requirements_input", "intake")
    .addConditionalEdges("architecture_approval", state => state.result.status === "approved" ? "implement" : "architecture")
    .addConditionalEdges("implement", state => !state.result.ok ? "failed"
      : state.result.status === "replan" ? "architecture"
      : state.result.status === "needs_input" ? "implementation_input" : state.evidence.sourceArchiveFileId ? "build" : "failed")
    .addEdge("implementation_input", "implement")
    .addConditionalEdges("build", state => state.result.ok ? "visual_review"
      : state.result.repairable && state.repeatedFailures < 2 ? "repair" : "repair_input")
    .addConditionalEdges("repair", state => state.result.status === "replan" ? "architecture"
      : state.result.status === "needs_input" ? "repair_input"
      : state.result.ok && state.evidence.sourceArchiveFileId ? "build" : "repair_input")
    .addEdge("repair_input", "repair")
    .addConditionalEdges("visual_review", state => !state.result.ok ? "failed"
      : state.result.status === "needs_input" ? recoverable ? "visual_input" : "failed"
      : state.result.status === "replan" ? "architecture"
      : state.result.status === "revise" ? "repair" : "validate_build")
    .addConditionalEdges("visual_input", state => state.result.status === "stale"
      || state.result.evidence.architectureHash !== state.evidence.approvedArchitectureHash
      || !state.evidence.approvedArchitectureHash ? "architecture"
      : ["buildId", ...packageKeys].every(key => state.evidence[key] && state.result.evidence[key] === state.evidence[key])
        ? "visual_review" : "build")
    .addConditionalEdges("validate_build", state => state.result.status === "replan" ? "architecture"
      : state.result.ok ? "ui_approval" : "build")
    .addConditionalEdges("ui_approval", state => state.result.status === "approved" ? "preview"
      : state.result.status === "stale" ? state.evidence.approvedArchitectureHash === state.evidence.architectureHash ? "build" : "architecture" : "implement")
    .addConditionalEdges("preview", state => recoverable && state.result.status === "needs_input" ? "ui_approval"
      : state.result.ok ? "deployment_approval" : "failed")
    .addConditionalEdges("deployment_approval", state => state.result.status === "approved" ? "deploy"
      : state.result.status === "stale" ? state.evidence.approvedArchitectureHash === state.evidence.architectureHash ? "build" : "architecture" : "implement")
    .addConditionalEdges("deploy", state => recoverable && state.result.status === "needs_input" ? "deployment_approval" : success(state))
    .addEdge("complete", END).addEdge("failed", END)
    .compile({ checkpointer });
}

function singleAgent(checkpointer: BaseCheckpointSaver, instructions: string, tools: string[],
  resumable = false, skills: string[] = []) {
  return new StateGraph(State)
    .addNode("respond", actionNode("respond", { kind: "agent", handler: "model", instructions, tools, skills }))
    .addNode("input", actionNode("input", {
      kind: "approval", handler: "input", instructions: "Provide the requested information to continue this task.",
    }))
    .addNode("complete", complete).addNode("failed", fail)
    .addEdge(START, "respond").addConditionalEdges("respond", state =>
      resumable && state.result.ok && state.result.status === "needs_input" ? "input" : success(state))
    .addEdge("input", "respond")
    .addEdge("complete", END).addEdge("failed", END).compile({ checkpointer });
}

export interface WorkflowDefinition {
  id: string;
  version: number;
  description: string;
  create: (checkpointer: BaseCheckpointSaver) => WorkflowGraph;
}

export type WorkflowGraph = Pick<ReturnType<typeof softwareFactory>, "getState"> & {
  invoke(input: typeof State.Update | Command<ActionResult, never, never> | null, config: RunnableConfig): Promise<unknown>;
};

export const builtins: WorkflowDefinition[] = [
  { id: "software-factory", version: 1,
    description: "Create, modify, test or deploy React/ASP.NET applications.",
    create: saver => softwareFactory(saver, false) },
  { id: "document", version: 1, description: "Create or revise Word documents and PowerPoint decks, or read uploaded documents.",
    create: saver => singleAgent(saver, "Handle the document request using real file tools. Do not generate a file unless requested.",
      [...fileTools, "generate_docx", "generate_pptx"]) },
  { id: "conversation", version: 1, description: "General conversation, explanations, or requests not matching a specialized workflow.",
    create: saver => singleAgent(saver, "Answer the user's question. Do not create applications, generate files or claim tool execution.", []) },
  { id: "azure-inspection", version: 1, description: "Read-only inspection of the configured Azure deployment profile and deployed project resources.",
    create: saver => {
      const graph = new StateGraph(State)
        .addNode("inspect", actionNode("inspect", agent("Inspect only the configured Azure profile/resources requested by the user. Never modify resources.",
          ["get_deployment_profile", "list_azure_project_resources", "get_azure_project_resource"])))
        .addNode("complete", complete).addNode("failed", fail)
        .addEdge(START, "inspect").addConditionalEdges("inspect", success)
        .addEdge("complete", END).addEdge("failed", END);
      return graph.compile({ checkpointer: saver });
    } },
  { id: "software-factory", version: 2,
    description: "Create, modify, test or deploy React/ASP.NET applications.", create: softwareFactory },
  { id: "document", version: 2, description: "Create or revise Word documents and PowerPoint decks, or read uploaded documents.",
    create: saver => singleAgent(saver, "Handle the document request using real file tools. Do not generate a file unless requested.",
      [...fileTools, "generate_docx", "generate_pptx"], true) },
  { id: "conversation", version: 2, description: "General conversation, explanations, or requests not matching a specialized workflow.",
    create: saver => singleAgent(saver, "Answer the user's question. Do not create applications, generate files or claim tool execution.", [], true) },
  { id: "azure-inspection", version: 2, description: "Read-only inspection of the configured Azure deployment profile and deployed project resources.",
    create: saver => singleAgent(saver, "Inspect only the configured Azure profile/resources requested by the user. Never modify resources.",
      ["get_deployment_profile", "list_azure_project_resources", "get_azure_project_resource"], true, ["software-factory"]) },
];

export class WorkflowRegistry {
  private readonly definitions = new Map<string, WorkflowDefinition>();
  constructor(definitions = builtins) {
    for (const definition of definitions) {
      const key = `${definition.id}@${definition.version}`;
      if (this.definitions.has(key) || !/^[a-z][a-z0-9-]*$/.test(definition.id)
        || !Number.isSafeInteger(definition.version) || definition.version < 1)
        throw new Error(`Invalid or duplicate workflow definition: ${key}.`);
      this.definitions.set(key, definition);
    }
  }
  get(id: string, version?: number): WorkflowDefinition {
    const found = version === undefined
      ? [...this.definitions.values()].filter(item => item.id === id).sort((a, b) => b.version - a.version)[0]
      : this.definitions.get(`${id}@${version}`);
    if (!found) throw new ProtocolError("Workflow definition/version is not registered.", 400);
    return found;
  }
  catalog() {
    return [...new Set([...this.definitions.values()].map(item => item.id))]
      .map(id => { const { version, description } = this.get(id); return { id, version, description }; });
  }
}
