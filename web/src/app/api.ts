import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';

export type Verdict = 'broken' | 'flaky' | 'suspect' | 'insufficient' | 'stable';
export type Outcome = 'passed' | 'failed' | 'skipped';

export interface TestSummary {
  testId: string;
  suite: string;
  name: string;
  verdict: Verdict;
  reason: string;
  runs: number;
  failures: number;
  flipRate: number;
  sameCommitFlips: number;
  trailingFailures: number;
  lastOutcome: Outcome;
  avgDurationSec: number;
  topFingerprint: string | null;
  quarantined: boolean;
}

export interface HistoryEntry {
  runSeq: number;
  runId: string;
  attempt: number;
  commit: string;
  outcome: Outcome;
  flakyInRun: boolean;
  durationSec: number;
  message: string | null;
  fingerprint: string | null;
}

export interface QuarantineView {
  testId: string;
  reason: string;
  owner: string;
  createdAt: string;
  consecutivePasses: number;
  releaseAfter: number;
  readyToRelease: boolean;
}

export interface TestDetail {
  summary: TestSummary;
  history: HistoryEntry[];
  fingerprints: { fingerprint: string; count: number }[];
  quarantine: QuarantineView | null;
}

@Injectable({ providedIn: 'root' })
export class LedgerApi {
  private readonly http = inject(HttpClient);

  branches(): Observable<string[]> {
    return this.http.get<string[]>('/api/branches');
  }

  tests(branch: string): Observable<TestSummary[]> {
    return this.http.get<TestSummary[]>('/api/tests', { params: { branch } });
  }

  detail(id: string, branch: string): Observable<TestDetail> {
    return this.http.get<TestDetail>('/api/test', { params: new HttpParams().set('id', id).set('branch', branch) });
  }

  quarantines(): Observable<QuarantineView[]> {
    return this.http.get<QuarantineView[]>('/api/quarantine');
  }

  quarantine(testId: string, reason: string, owner: string): Observable<QuarantineView> {
    return this.http.post<QuarantineView>('/api/quarantine', { testId, reason, owner });
  }

  release(testId: string): Observable<void> {
    return this.http.delete<void>('/api/quarantine', { params: { id: testId } });
  }
}
