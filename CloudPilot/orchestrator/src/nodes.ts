import { createHash } from "node:crypto";
import { Annotation, interrupt } from "@langchain/langgraph";
import { type Action, type ActionResult, type Evidence, ProtocolError, resultSchema } from "./protocol.js";

export const State = Annotation.Root({
  executionId: Annotation<string>(),
  turnId: Annotation<string>(),
  step: Annotation<number>({ reducer: (_, value) => value, default: () => 0 }),
  evidence: Annotation<Evidence>({ reducer: (_, value) => value, default: () => ({}) }),
  result: Annotation<ActionResult>(),
  lastActionId: Annotation<string>(),
  lastResultHash: Annotation<string>(),
  failureSignature: Annotation<string>(),
  repeatedFailures: Annotation<number>({ reducer: (_, value) => value, default: () => 0 }),
  finalStatus: Annotation<"completed" | "failed">(),
});
export type WorkflowState = typeof State.State;

export function resultHash(result: ActionResult): string {
  const canonical = { ...result, evidence: Object.fromEntries(Object.entries(result.evidence).sort()) };
  return createHash("sha256").update(JSON.stringify(canonical)).digest("hex");
}

export type ActionSpec = Partial<Omit<Action, "id" | "name" | "afterTurnId">>
  & Pick<Action, "kind" | "handler">;

export function actionNode(name: string, spec: ActionSpec | ((state: WorkflowState) => ActionSpec),
  onResult?: (state: WorkflowState, result: ActionResult, action: Action) => typeof State.Update) {
  return async (state: WorkflowState): Promise<typeof State.Update> => {
    if (state.step >= 1000) throw new ProtocolError("Workflow action budget exhausted.");
    const config = typeof spec === "function" ? spec(state) : spec;
    const action: Action = {
      skills: [], tools: [], instructions: "", arguments: {}, includeScreenshots: false,
      replyPolicy: "reply",
      binding: {}, expectedPhrase: "", ...config,
      id: `${state.executionId}:${state.step}:${name}`, name, afterTurnId: state.turnId,
    };
    const result = resultSchema.parse(interrupt(action));
    if (action.kind === "approval" && result.status === "approved") {
      if (result.turnId === action.afterTurnId
        || Object.entries(action.binding).some(([key, value]) => result.evidence[key] !== value)) {
        throw new ProtocolError("Approval does not match a later turn and the current revision.");
      }
    }
    return {
      result, evidence: { ...state.evidence, ...result.evidence }, step: state.step + 1, turnId: result.turnId,
      lastActionId: action.id, lastResultHash: resultHash(result),
      ...onResult?.(state, result, action),
    };
  };
}

export function binding(state: WorkflowState, keys: string[]): Evidence {
  return Object.fromEntries(keys.map(key => {
    const value = state.evidence[key];
    if (!value) throw new ProtocolError(`Missing authoritative workflow evidence: ${key}.`);
    return [key, value];
  }));
}

export const complete = () => ({ finalStatus: "completed" as const });
export const fail = () => ({ finalStatus: "failed" as const });
