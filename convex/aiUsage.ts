import { v } from "convex/values";
import { mutation } from "./_generated/server";
import { requireServer, serverArgs } from "./serverAuth";

/**
 * Claims one of this month's Foundry chatbot questions, shared by all users.
 * Returns allowed: false once the limit is reached. Months are in UTC.
 */
export const claimFoundryQuestion = mutation({
  args: { ...serverArgs, monthlyLimit: v.number() },
  handler: async (ctx, { serverSecret, monthlyLimit }) => {
    requireServer(serverSecret);

    const month = new Date().toISOString().slice(0, 7);
    const usage = await ctx.db
      .query("aiUsage")
      .withIndex("by_month", (q) => q.eq("month", month))
      .unique();
    const used = usage?.foundryQuestions ?? 0;

    if (used >= monthlyLimit) {
      return { allowed: false, used };
    }

    if (usage) {
      await ctx.db.patch(usage._id, { foundryQuestions: used + 1 });
    } else {
      await ctx.db.insert("aiUsage", { month, foundryQuestions: 1 });
    }
    return { allowed: true, used: used + 1 };
  },
});
