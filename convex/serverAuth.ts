import { v } from "convex/values";

/**
 * Argument for functions that only the .NET API may call. These run from
 * background jobs, where there is no signed-in user to check instead.
 */
export const serverArgs = { serverSecret: v.string() };

/** Rejects the call unless it carries this deployment's SERVER_SECRET. */
export function requireServer(serverSecret: string): void {
  const expected = process.env.SERVER_SECRET;
  // An unset secret must reject every call, not allow every call.
  if (!expected || serverSecret !== expected) {
    throw new Error("Forbidden");
  }
}
