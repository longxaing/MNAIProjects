import { z } from "zod";

export const identifier = z.string().min(1).max(128).regex(/^[a-zA-Z0-9_.:@-]+$/);
export const evidenceSchema = z.record(z.string().max(80).regex(/^[a-z][a-zA-Z0-9]*$/), z.string().max(2048))
  .refine(value => Object.keys(value).length <= 32, "Too many evidence fields.");
export type Evidence = z.infer<typeof evidenceSchema>;

export const resultSchema = z.object({
  ok: z.boolean(),
  status: z.enum(["complete", "revise", "replan", "needs_input", "approved", "feedback", "stale"]),
  turnId: identifier,
  evidence: evidenceSchema.default({}),
  repairable: z.boolean().default(false),
  failureSignature: z.string().max(2000).optional(),
  error: z.string().max(4000).optional(),
}).strict();
export type ActionResult = z.infer<typeof resultSchema>;

export type JsonValue = null | string | number | boolean | JsonValue[] | { [key: string]: JsonValue };

export interface Action {
  id: string;
  kind: "agent" | "tool" | "method" | "approval";
  name: string;
  handler: string;
  skills: string[];
  tools: string[];
  instructions: string;
  arguments: Record<string, JsonValue>;
  includeScreenshots: boolean;
  replyPolicy: "reply" | "internal" | "architecture" | "source";
  afterTurnId: string;
  binding: Evidence;
  expectedPhrase: string;
}

export const identitySchema = z.object({ ownerId: identifier, threadId: identifier });
export const openSchema = identitySchema.extend({
  runId: identifier,
  turnId: identifier,
  workflowId: identifier.optional(),
  executionId: identifier.optional(),
}).strict();
export const resumeSchema = identitySchema.extend({
  executionId: identifier,
  actionId: z.string().min(1).max(300),
  result: resultSchema,
}).strict();
export type OpenRequest = z.infer<typeof openSchema>;
export type ResumeRequest = z.infer<typeof resumeSchema>;

export interface Snapshot {
  executionId: string;
  workflowId: string;
  workflowVersion: number;
  status: "running" | "waiting" | "completed" | "failed";
  evidence: Evidence;
  action?: Action;
  error?: string;
}

export interface Routing {
  needsRouting: true;
  workflows: { id: string; version: number; description: string }[];
  activeExecutions: Snapshot[];
  activeExecution?: Snapshot;
}

export class ProtocolError extends Error {
  constructor(message: string, readonly statusCode = 409) { super(message); }
}
