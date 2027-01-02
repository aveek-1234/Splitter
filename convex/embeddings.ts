import { v } from "convex/values";
import { query } from "./_generated/server";
import { Doc, Id } from "./_generated/dataModel";
import { requireServer, serverArgs } from "./serverAuth";

export type EmbeddableDocument = {
  sourceTable: "expenses" | "settlements";
  sourceId: string;
  text: string;
  /** Everyone who may find this record. Must match loadUserChatData in chatbot.ts. */
  participantIds: Id<"users">[];
};

type UserMap = Map<Id<"users">, Doc<"users">>;
type GroupMap = Map<Id<"groups">, Doc<"groups">>;

/** Joins the parts that have a value into sentences, which embed better than key:value text. */
function toSentences(parts: (string | false | undefined)[]): string {
  return parts
    .filter(Boolean)
    .map((part) => `${part}.`)
    .join(" ");
}

function buildExpenseDocument(
  expense: Doc<"expenses">,
  userById: UserMap,
  groupById: GroupMap,
): EmbeddableDocument {
  const paidByUser = userById.get(expense.paidByUserId);
  const group = expense.groupId ? groupById.get(expense.groupId) : undefined;
  const participantIds = [
    ...new Set([
      expense.paidByUserId,
      ...expense.splits.map((split) => split.userId),
    ]),
  ];
  const sharedWith = participantIds
    .filter((userId) => userId !== expense.paidByUserId)
    .map((userId) => userById.get(userId)?.name ?? "Unknown user");

  return {
    sourceTable: "expenses",
    sourceId: expense._id,
    text: toSentences([
      expense.description,
      expense.category && `Category: ${expense.category}`,
      group && `Group: ${group.name}`,
      `Paid by ${paidByUser?.name ?? "Unknown user"}`,
      sharedWith.length > 0 && `Shared with ${sharedWith.join(", ")}`,
    ]),
    participantIds,
  };
}

function buildSettlementDocument(
  settlement: Doc<"settlements">,
  userById: UserMap,
  groupById: GroupMap,
): EmbeddableDocument {
  const paidByUser = userById.get(settlement.paidByUserId);
  const receivedByUser = userById.get(settlement.receivedByUserId);
  const group = settlement.groupId
    ? groupById.get(settlement.groupId)
    : undefined;

  return {
    sourceTable: "settlements",
    sourceId: settlement._id,
    text: toSentences([
      settlement.note,
      `Settlement paid by ${paidByUser?.name ?? "Unknown user"} to ${receivedByUser?.name ?? "Unknown user"}`,
      group && `Group: ${group.name}`,
    ]),
    participantIds: [settlement.paidByUserId, settlement.receivedByUserId],
  };
}

export const getEmbeddableDocument = query({
  args: {
    ...serverArgs,
    sourceTable: v.union(v.literal("expenses"), v.literal("settlements")),
    sourceId: v.string(),
  },
  handler: async (ctx, { serverSecret, sourceTable, sourceId }) => {
    requireServer(serverSecret);

    const [users, groups] = await Promise.all([
      ctx.db.query("users").collect(),
      ctx.db.query("groups").collect(),
    ]);

    const userById = new Map(users.map((user) => [user._id, user]));
    const groupById = new Map(groups.map((group) => [group._id, group]));

    if (sourceTable === "expenses") {
      const expense = await ctx.db.get(sourceId as Id<"expenses">);
      if (!expense) {
        return null;
      }

      return buildExpenseDocument(expense, userById, groupById);
    }

    const settlement = await ctx.db.get(sourceId as Id<"settlements">);
    if (!settlement) {
      return null;
    }

    return buildSettlementDocument(settlement, userById, groupById);
  },
});

export const getAllEmbeddableDocuments = query({
  args: serverArgs,
  handler: async (ctx, { serverSecret }) => {
    requireServer(serverSecret);

    const [users, groups, expenses, settlements] = await Promise.all([
      ctx.db.query("users").collect(),
      ctx.db.query("groups").collect(),
      ctx.db.query("expenses").collect(),
      ctx.db.query("settlements").collect(),
    ]);

    const userById = new Map(users.map((user) => [user._id, user]));
    const groupById = new Map(groups.map((group) => [group._id, group]));

    const documents: EmbeddableDocument[] = [];

    for (const expense of expenses) {
      documents.push(buildExpenseDocument(expense, userById, groupById));
    }

    for (const settlement of settlements) {
      documents.push(buildSettlementDocument(settlement, userById, groupById));
    }

    return documents;
  },
});
