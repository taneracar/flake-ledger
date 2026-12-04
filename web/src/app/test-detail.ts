import { Component, computed, input, output, signal } from '@angular/core';
import type { TestDetail } from './api';
import { VERDICT_LABEL, groupByCommit, outcomeLabel, percent, shortSha, validateQuarantine } from './format';

@Component({
  selector: 'app-test-detail',
  templateUrl: './test-detail.html',
})
export class TestDetailPanel {
  readonly detail = input.required<TestDetail>();
  readonly busy = input(false);
  readonly error = input<string | null>(null);
  readonly quarantine = output<{ reason: string; owner: string }>();
  readonly release = output<string>();
  readonly close = output<void>();

  protected readonly reason = signal('');
  protected readonly owner = signal('');
  protected readonly submitted = signal(false);

  protected readonly s = computed(() => this.detail().summary);
  protected readonly groups = computed(() => groupByCommit(this.detail().history));
  protected readonly errors = computed(() => validateQuarantine(this.reason(), this.owner()));
  protected readonly canQuarantine = computed(() => {
    const v = this.s().verdict;
    return !this.s().quarantined && (v === 'flaky' || v === 'suspect');
  });

  protected readonly label = VERDICT_LABEL;
  protected readonly percent = percent;
  protected readonly shortSha = shortSha;
  protected readonly outcomeLabel = outcomeLabel;

  protected submit(event: Event): void {
    event.preventDefault();
    this.submitted.set(true);
    if (Object.keys(this.errors()).length > 0) return;
    this.quarantine.emit({ reason: this.reason().trim(), owner: this.owner().trim() });
  }

  protected value(event: Event): string {
    return (event.target as HTMLInputElement).value;
  }
}
