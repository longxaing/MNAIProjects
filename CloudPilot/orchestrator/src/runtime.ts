import { randomUUID } from "node:crypto";
import Database from "better-sqlite3";
import { SqliteSaver } from "@langchain/langgraph-checkpoint-sqlite";
import { Command } from "@langchain/langgraph";
import { resultHash, type WorkflowState } from "./nodes.js";
import { type Action, type ActionResult, type OpenRequest, type ResumeRequest, type Routing, type Snapshot, ProtocolError } from "./protocol.js";
import { WorkflowRegistry, type WorkflowGraph } from "./workflows.js";

interface ExecutionRow {
  id: string; owner: string; thread: string; workflow: string; version: number;
  initial_turn: string; status: string; error?: string | null;
}

export class WorkflowRuntime {
  readonly db: Database.Database;
  private readonly saver: SqliteSaver;
  private readonly locks = new Map<string, Promise<unknown>>();
  private readonly graphs = new Map<string, WorkflowGraph>();

  constructor(path: string, readonly registry = new WorkflowRegistry()) {
    for (const name of ["LANGSMITH_TRACING", "LANGCHAIN_TRACING_V2", "LANGCHAIN_TRACING"]) {
      const value = process.env[name]?.toLowerCase();
      if (value && value !== "false" && value !== "0")
        throw new Error("External LangSmith tracing must be disabled for the private harness.");
    }
    this.db = new Database(path);
    this.db.pragma("journal_mode = WAL");
    this.db.pragma("busy_timeout = 5000");
    this.db.exec(`
      CREATE TABLE IF NOT EXISTS workflow_executions (
        id TEXT PRIMARY KEY, owner TEXT NOT NULL, thread TEXT NOT NULL,
        workflow TEXT NOT NULL, version INTEGER NOT NULL, initial_turn TEXT NOT NULL,
        status TEXT NOT NULL DEFAULT 'active', created INTEGER NOT NULL, error TEXT);
      CREATE INDEX IF NOT EXISTS workflow_active ON workflow_executions(owner, thread, status);
      CREATE TABLE IF NOT EXISTS workflow_turns (
        run TEXT PRIMARY KEY, owner TEXT NOT NULL, thread TEXT NOT NULL, execution TEXT NOT NULL);`);
    if (!(this.db.prepare("PRAGMA table_info(workflow_executions)").all() as { name: string }[]).some(column => column.name === "error"))
      this.db.exec("ALTER TABLE workflow_executions ADD COLUMN error TEXT");
    this.saver = new SqliteSaver(this.db);
  }

  private graph(row: ExecutionRow) {
    const key = `${row.workflow}@${row.version}`;
    let graph = this.graphs.get(key);
    if (!graph) {
      graph = this.registry.get(row.workflow, row.version).create(this.saver);
      this.graphs.set(key, graph);
    }
    return graph;
  }

  private config(id: string) { return { configurable: { thread_id: id }, durability: "sync" as const, recursionLimit: 200 }; }

  private async locked<T>(owner: string, thread: string, work: () => Promise<T>): Promise<T> {
    const key = JSON.stringify([owner, thread]);
    const previous = this.locks.get(key) ?? Promise.resolve();
    const current = previous.catch(() => {}).then(work);
    this.locks.set(key, current);
    try { return await current; }
    finally { if (this.locks.get(key) === current) this.locks.delete(key); }
  }

  private owned(id: string, owner: string, thread: string): ExecutionRow {
    const row = this.db.prepare("SELECT * FROM workflow_executions WHERE id = ? AND owner = ? AND thread = ?")
      .get(id, owner, thread) as ExecutionRow | undefined;
    if (!row) throw new ProtocolError("Workflow execution not found.", 404);
    return row;
  }

  async open(request: OpenRequest): Promise<Snapshot | Routing> {
    return this.locked(request.ownerId, request.threadId, async () => {
      const existing = this.db.prepare("SELECT execution, owner, thread FROM workflow_turns WHERE run = ?")
        .get(request.runId) as { execution: string; owner: string; thread: string } | undefined;
      if (existing && (existing.owner !== request.ownerId || existing.thread !== request.threadId))
        throw new ProtocolError("Run identity does not match.", 404);
      let row: ExecutionRow | undefined;
      if (existing) {
        row = this.owned(existing.execution, request.ownerId, request.threadId);
        if (request.executionId && row.id !== request.executionId
          || request.workflowId && row.workflow !== request.workflowId)
          throw new ProtocolError("A run cannot switch workflow executions.");
      } else if (request.executionId) {
        row = this.owned(request.executionId, request.ownerId, request.threadId);
        if (request.workflowId && row.workflow !== request.workflowId)
          throw new ProtocolError("Workflow ID does not match execution.");
      } else if (!request.workflowId) {
        const active = this.db.prepare("SELECT * FROM workflow_executions WHERE owner = ? AND thread = ? AND status = 'active'")
          .all(request.ownerId, request.threadId) as ExecutionRow[];
        const snapshots = (await Promise.all(active.map(row => this.snapshot(row)))).filter(item => item.action);
        // Fetch full tool arguments only after selection; routing candidates are metadata, not executable actions.
        const choices = snapshots.map((snapshot): Snapshot => ({ ...snapshot,
          evidence: snapshot.evidence.projectSlug ? { projectSlug: snapshot.evidence.projectSlug } : {},
          action: snapshot.action ? { ...snapshot.action, arguments: {}, binding: {}, instructions: "", skills: [], tools: [] } : undefined,
        }));
        return { needsRouting: true, workflows: this.registry.catalog(), activeExecutions: choices,
          ...(choices.length === 1 ? { activeExecution: choices[0] } : {}) };
      }
      row = this.db.transaction(() => {
        let selected = row;
        if (!selected) {
          const definition = this.registry.get(request.workflowId!);
          selected = { id: randomUUID(), owner: request.ownerId, thread: request.threadId,
            workflow: definition.id, version: definition.version, initial_turn: request.turnId, status: "active" };
          this.db.prepare("INSERT INTO workflow_executions(id,owner,thread,workflow,version,initial_turn,created) VALUES(?,?,?,?,?,?,?)")
            .run(selected.id, selected.owner, selected.thread, selected.workflow, selected.version, selected.initial_turn, Date.now());
        }
        this.db.prepare("INSERT OR IGNORE INTO workflow_turns(run,owner,thread,execution) VALUES(?,?,?,?)")
          .run(request.runId, request.ownerId, request.threadId, selected.id);
        return selected;
      })();
      return this.snapshot(row);
    });
  }

  async resume(request: ResumeRequest): Promise<Snapshot> {
    return this.locked(request.ownerId, request.threadId, async () => {
      const row = this.owned(request.executionId, request.ownerId, request.threadId);
      await this.snapshot(row);
      if (row.error) throw new ProtocolError("This workflow execution failed and will not replay actions.");
      const graph = this.graph(row);
      const state = await graph.getState(this.config(row.id));
      const values = state.values as WorkflowState;
      if (values.lastActionId === request.actionId) {
        if (values.lastResultHash !== resultHash(request.result))
          throw new ProtocolError("An acknowledged action cannot receive a different result.");
        return this.snapshot(row);
      }
      const action = state.tasks.flatMap(task => task.interrupts).map(item => item.value as Action)[0];
      if (!action || action.id !== request.actionId) throw new ProtocolError("Action is stale or already acknowledged.");
      if (action.kind === "approval") {
        if (request.result.turnId === action.afterTurnId)
          throw new ProtocolError("Approval/input requires a later turn.");
        if (request.result.status === "approved" && (!request.result.ok
          || Object.entries(action.binding).some(([key, value]) => request.result.evidence[key] !== value)))
          throw new ProtocolError("Approval does not match the current revision.");
      }
      try {
        await graph.invoke(new Command<ActionResult, never, never>({ resume: request.result }), this.config(row.id));
      } catch (error) { return this.failExecution(row, error); }
      return this.snapshot(row);
    });
  }

  private async snapshot(row: ExecutionRow): Promise<Snapshot> {
    if (row.status === "failed" && row.error) return this.failedSnapshot(row);
    try { return await this.readSnapshot(row); }
    catch (error) { return this.failExecution(row, error); }
  }

  private failedSnapshot(row: ExecutionRow): Snapshot {
    return { executionId: row.id, workflowId: row.workflow, workflowVersion: row.version,
      status: "failed", evidence: {}, error: row.error ?? "Workflow control transition failed." };
  }

  private failExecution(row: ExecutionRow, error: unknown): Snapshot {
    const message = (error instanceof ProtocolError && error.message
      ? error.message : "Workflow control transition failed; inspect the retained checkpoint before recovery.").slice(0, 4000);
    this.db.prepare("UPDATE workflow_executions SET status = 'failed', error = ? WHERE id = ?").run(message, row.id);
    row.status = "failed"; row.error = message;
    return this.failedSnapshot(row);
  }

  private async readSnapshot(row: ExecutionRow): Promise<Snapshot> {
    const graph = this.graph(row);
    let state = await graph.getState(this.config(row.id));
    if (!(state.values as Partial<WorkflowState>).executionId) {
      await graph.invoke({ executionId: row.id, turnId: row.initial_turn }, this.config(row.id));
      state = await graph.getState(this.config(row.id));
    } else if (state.next.length && !state.tasks.some(task => task.interrupts.length)) {
      // Nodes have no external side effects; finishing an uncommitted transition after a crash is safe.
      await graph.invoke(null, this.config(row.id));
      state = await graph.getState(this.config(row.id));
    }
    const values = state.values as WorkflowState;
    const action = state.tasks.flatMap(task => task.interrupts).map(item => item.value as Action)[0];
    const status = values.finalStatus ?? (action?.kind === "approval" ? "waiting" : "running");
    if (!action && !values.finalStatus) throw new ProtocolError("Workflow has no actionable checkpoint.");
    if (values.finalStatus)
      this.db.prepare("UPDATE workflow_executions SET status = ? WHERE id = ?").run(status, row.id);
    return { executionId: row.id, workflowId: row.workflow, workflowVersion: row.version, status,
      evidence: values.evidence ?? {}, action, ...(values.finalStatus === "failed" ? { error: values.result?.error ?? "Workflow stage failed." } : {}) };
  }

  close() { this.db.close(); }
}
