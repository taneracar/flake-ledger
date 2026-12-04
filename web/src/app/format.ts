import type { HistoryEntry, TestSummary, Verdict } from './api';

export const VERDICTS: readonly Verdict[] = ['broken', 'flaky', 'suspect', 'insufficient', 'stable'];

export const VERDICT_LABEL: Record<Verdict, string> = {
  broken: 'Broken',
  flaky: 'Flaky',
  suspect: 'Suspect',
  insufficient: 'Not enough data',
  stable: 'Stable',
};

export function percent(rate: number): string {
  if (!Number.isFinite(rate) || rate <= 0) return '0%';
  const p = rate * 100;
  return p < 1 ? '<1%' : `${Math.round(p)}%`;
}

export function shortSha(sha: string): string {
  return sha.slice(0, 7);
}

export function counts(tests: readonly TestSummary[]): Record<Verdict, number> {
  const out = { broken: 0, flaky: 0, suspect: 0, insufficient: 0, stable: 0 } as Record<Verdict, number>;
  for (const t of tests) out[t.verdict]++;
  return out;
}

export function filterTests(tests: readonly TestSummary[], verdict: Verdict | 'all', query: string): TestSummary[] {
  const q = query.trim().toLowerCase();
  return tests.filter((t) => (verdict === 'all' || t.verdict === verdict) && (!q || t.testId.toLowerCase().includes(q)));
}

export interface CommitGroup {
  commit: string;
  entries: HistoryEntry[];
  /** True when the same commit both passed and failed (or passed only after a retry). */
  mixed: boolean;
}

/**
 * Groups history (any order) into commits, oldest first, attempts in run order, so the outcome
 * strip reads left → right in time and same-commit flips sit next to each other.
 */
export function groupByCommit(history: readonly HistoryEntry[]): CommitGroup[] {
  const sorted = [...history].sort((a, b) => a.runSeq - b.runSeq);
  const groups: CommitGroup[] = [];
  const byCommit = new Map<string, CommitGroup>();
  for (const h of sorted) {
    const key = h.commit.toLowerCase();
    let g = byCommit.get(key);
    if (!g) {
      g = { commit: h.commit, entries: [], mixed: false };
      byCommit.set(key, g);
      groups.push(g);
    }
    g.entries.push(h);
  }
  for (const g of groups) {
    const pass = g.entries.some((e) => e.outcome === 'passed');
    const fail = g.entries.some((e) => e.outcome === 'failed');
    g.mixed = (pass && fail) || g.entries.some((e) => e.flakyInRun);
  }
  return groups;
}

export function outcomeLabel(h: HistoryEntry): string {
  const base = h.flakyInRun ? 'passed after retry' : h.outcome;
  return `${shortSha(h.commit)} · run ${h.runId} attempt ${h.attempt}: ${base}`;
}

/** Validation for the quarantine form; returns field → message. */
export function validateQuarantine(reason: string, owner: string): Partial<Record<'reason' | 'owner', string>> {
  const errors: Partial<Record<'reason' | 'owner', string>> = {};
  if (!reason.trim()) errors.reason = 'Say why it is being quarantined.';
  else if (reason.length > 500) errors.reason = 'Keep it under 500 characters.';
  if (!owner.trim()) errors.owner = 'Someone has to own the fix.';
  else if (owner.length > 100) errors.owner = 'Keep it under 100 characters.';
  return errors;
}
