import { CommonModule } from '@angular/common';
import { HttpErrorResponse } from '@angular/common/http';
import { Component, Input, OnDestroy, OnInit, inject } from '@angular/core';
import {
  OpportunityExportStatus,
  RetentionRiskCustomer,
  RetentionTrainingStatus
} from '../shared/models';
import { SalesService } from './sales.service';

@Component({
  selector: 'app-opportunity-insights',
  standalone: true,
  imports: [CommonModule],
  templateUrl: './opportunity-insights.component.html',
  styleUrl: './opportunity-insights.component.css'
})
export class OpportunityInsightsComponent implements OnInit, OnDestroy {
  private readonly salesService = inject(SalesService);
  private exportPollTimer: ReturnType<typeof setTimeout> | null = null;
  private trainingPollTimer: ReturnType<typeof setTimeout> | null = null;

  @Input() isAdmin = false;

  operationName = '';
  status: OpportunityExportStatus | null = null;
  startingExport = false;
  loadingStatus = false;
  error = '';
  trainingJobName = '';
  trainingStatus: RetentionTrainingStatus | null = null;
  showAllRiskCustomers = false;
  startingTraining = false;
  loadingTrainingStatus = false;
  trainingError = '';
  awaitingExportForRanking = false;
  readonly savingNotRiskyFeedback = new Set<string>();
  readonly savedNotRiskyFeedback = new Set<string>();
  readonly notRiskyFeedbackErrors = new Map<string, string>();

  ngOnInit() {
    if (!this.isAdmin) return;

    this.trainingJobName = localStorage.getItem('retentionTrainingJobName') || '';
    if (this.trainingJobName) this.refreshTrainingStatus(true);
  }

  ngOnDestroy() {
    this.clearExportPoll();
    this.clearTrainingPoll();
  }

  startExport() {
    if (this.startingExport || this.status?.state === 'running') return;

    this.clearExportPoll();
    this.startingExport = true;
    this.operationName = '';
    this.status = null;
    this.error = '';
    this.salesService.startOpportunityExport().subscribe({
      next: result => {
        this.operationName = result.operationName;
        this.status = {
          operationName: result.operationName,
          isDone: false,
          state: 'running'
        };
        this.startingExport = false;
        this.scheduleExportPoll(120000);
      },
      error: error => {
        this.error = this.getErrorMessage(error, 'Unable to start the data export.');
        this.startingExport = false;
      }
    });
  }

  refreshSnapshot() {
    if (this.startingExport || this.status?.state === 'running') return;
    if (!window.confirm('Refreshing data will remove the current account rankings. Continue?')) return;

    this.clearTrainingPoll();
    this.trainingJobName = '';
    this.trainingStatus = null;
    this.trainingError = '';
    localStorage.removeItem('retentionTrainingJobName');
    this.awaitingExportForRanking = true;
    this.startExport();
  }

  private refreshStatus() {
    if (!this.operationName || this.loadingStatus || this.status?.isDone) return;

    this.loadingStatus = true;
    this.error = '';
    this.salesService.getOpportunityExportStatus(this.operationName).subscribe({
      next: status => {
        this.status = status;
        this.loadingStatus = false;
        if (status.isDone) {
          this.clearExportPoll();
          if (this.awaitingExportForRanking && status.state === 'succeeded') {
            this.awaitingExportForRanking = false;
          }
        }
        else this.scheduleExportPoll();
      },
      error: error => {
        this.error = this.getErrorMessage(error, 'Unable to retrieve the export status.');
        this.loadingStatus = false;
        this.scheduleExportPoll();
      }
    });
  }

  startRetentionTraining() {
    if (this.startingTraining || this.trainingStatus && !this.trainingStatus.isDone) return;

    this.startingTraining = true;
    this.trainingError = '';
    this.salesService.startRetentionTraining().subscribe({
      next: accepted => {
        this.trainingJobName = accepted.jobName;
        localStorage.setItem('retentionTrainingJobName', accepted.jobName);
        this.trainingStatus = {
          jobName: accepted.jobName,
          isDone: false,
          state: 'queued'
        };
        this.startingTraining = false;
        this.scheduleTrainingPoll();
      },
      error: error => {
        this.trainingError = this.getErrorMessage(error, 'Unable to start retention training.');
        this.startingTraining = false;
      }
    });
  }

  private refreshTrainingStatus(silent = false) {
    if (!this.trainingJobName || this.loadingTrainingStatus) return;

    this.loadingTrainingStatus = true;
    if (!silent) this.trainingError = '';
    this.salesService.getRetentionTrainingStatus(this.trainingJobName).subscribe({
      next: status => {
        this.trainingStatus = status;
        this.loadingTrainingStatus = false;
        if (status.error) this.trainingError = status.error;
        if (status.isDone) this.clearTrainingPoll();
        else this.scheduleTrainingPoll();
      },
      error: error => {
        if (error.status === 400) {
          localStorage.removeItem('retentionTrainingJobName');
          this.trainingJobName = '';
          this.trainingStatus = null;
          this.trainingError = 'The saved Vertex AI job reference is invalid for this project or region and was cleared. This does not cancel any job that may already be running.';
        } else {
          this.trainingError = this.getErrorMessage(error, 'Unable to retrieve retention training status.');
          this.scheduleTrainingPoll();
        }
        this.loadingTrainingStatus = false;
      }
    });
  }

  get displayedRiskCustomers(): RetentionRiskCustomer[] {
    const customers = this.trainingStatus?.metrics?.riskCustomers ?? [];
    return this.showAllRiskCustomers
      ? customers
      : customers.filter(customer => customer.priority !== 'lower');
  }

  feedbackKey(customerNumber: number, snapshotTime: string | null | undefined): string {
    return `${snapshotTime ?? ''}:${customerNumber}`;
  }

  recordNotRiskyFeedback(customerNumber: number, snapshotTime: string | null | undefined) {
    if (!snapshotTime) return;

    const key = this.feedbackKey(customerNumber, snapshotTime);
    if (this.savingNotRiskyFeedback.has(key) || this.savedNotRiskyFeedback.has(key)) return;

    this.savingNotRiskyFeedback.add(key);
    this.notRiskyFeedbackErrors.delete(key);
    this.salesService.recordNotRiskyFeedback({
      customerNumber,
      scoringSnapshotTime: snapshotTime
    }).subscribe({
      next: () => {
        this.savingNotRiskyFeedback.delete(key);
        this.savedNotRiskyFeedback.add(key);
      },
      error: error => {
        this.savingNotRiskyFeedback.delete(key);
        this.notRiskyFeedbackErrors.set(
          key,
          this.getErrorMessage(error, 'Unable to save feedback.')
        );
      }
    });
  }

  private scheduleExportPoll(delay = 10000) {
    this.clearExportPoll();
    if (this.status?.isDone) return;
    this.exportPollTimer = setTimeout(() => this.refreshStatus(), delay);
  }

  private clearExportPoll() {
    if (this.exportPollTimer === null) return;
    clearTimeout(this.exportPollTimer);
    this.exportPollTimer = null;
  }

  private scheduleTrainingPoll() {
    this.clearTrainingPoll();
    if (!this.trainingJobName || this.trainingStatus?.isDone) return;
    this.trainingPollTimer = setTimeout(() => this.refreshTrainingStatus(true), 10000);
  }

  private clearTrainingPoll() {
    if (this.trainingPollTimer === null) return;
    clearTimeout(this.trainingPollTimer);
    this.trainingPollTimer = null;
  }

  private getErrorMessage(error: HttpErrorResponse, fallback: string): string {
    return error.error?.detail || error.error?.message || `${fallback} (${error.status || 'network error'}).`;
  }
}
