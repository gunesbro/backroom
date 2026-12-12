// Plan limits (docs/contracts/phase-2.md, flow 12 and "Server details (step 20, ...)"). Types only.

/**
 * Where an organization's visible history starts in one conversation: messages with a `seq` below `visibleFromSeq`
 * exist but are hidden by the plan. Absent when nothing is hidden.
 */
export type HistoryBoundary = {
  /** The time the visible history starts (ISO 8601). */
  visibleFrom: string;
  visibleFromSeq: number;
  reason: string;
};

/** `GET .../settings/limits` as any member reads it; `null` is unlimited. */
export type PlanLimits = {
  visibleHistoryDays: number | null;
  fileQuotaBytes: number | null;
};
