import { CommonModule } from '@angular/common';
import { HttpErrorResponse } from '@angular/common/http';
import { Component, HostListener, Input, OnDestroy, OnInit, inject } from '@angular/core';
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
  trainingJobName = '';
  trainingStatus: RetentionTrainingStatus | null = null;
  showAllRiskCustomers = false;
  startingTraining = false;
  loadingTrainingStatus = false;
  trainingError = '';
  awaitingExportForRanking = false;
  showTrainingConfirmation = false;
  readonly savingNotRiskyFeedback = new Set<string>();
  readonly savedNotRiskyFeedback = new Set<string>();
  readonly notRiskyFeedbackErrors = new Map<string, string>();

  ngOnInit() {
    if (!this.isAdmin) return;

    if (localStorage.getItem('rankingExportPending') === 'true') {
      this.awaitingExportForRanking = true;
      this.operationName = localStorage.getItem('rankingExportOperationName') || '';
      if (this.operationName) {
        this.status = {
          operationName: this.operationName,
          isDone: false,
          state: 'running'
        };
        this.refreshStatus();
      } else {
        this.clearPendingExport();
        this.awaitingExportForRanking = false;
        this.trainingError = 'The data export status could not be restored. Generate rankings again to retry.';
      }
      return;
    }

    this.trainingJobName = localStorage.getItem('retentionTrainingJobName') || '';
    if (this.trainingJobName) this.refreshTrainingStatus(true);
  }

  ngOnDestroy() {
    this.clearExportPoll();
    this.clearTrainingPoll();
  }

  get isGenerationInProgress(): boolean {
    return this.startingExport ||
      this.awaitingExportForRanking ||
      this.startingTraining ||
      (this.loadingTrainingStatus && Boolean(this.trainingJobName)) ||
      Boolean(this.trainingStatus && !this.trainingStatus.isDone);
  }

  requestRetentionTraining() {
    if (this.isGenerationInProgress) return;
    this.showTrainingConfirmation = true;
  }

  confirmRetentionTraining() {
    if (!this.showTrainingConfirmation || this.isGenerationInProgress) return;
    this.showTrainingConfirmation = false;
    this.startRetentionTraining();
  }

  closeTrainingConfirmation() {
    this.showTrainingConfirmation = false;
  }

  @HostListener('document:keydown.escape')
  onEscapeKey() {
    this.closeTrainingConfirmation();
  }

  private startExportForRanking() {
    this.clearExportPoll();
    this.startingExport = true;
    this.awaitingExportForRanking = true;
    this.operationName = '';
    this.status = null;
    localStorage.setItem('rankingExportPending', 'true');
    localStorage.removeItem('rankingExportOperationName');
    this.salesService.startOpportunityExport().subscribe({
      next: result => {
        this.operationName = result.operationName;
        localStorage.setItem('rankingExportOperationName', result.operationName);
        this.status = {
          operationName: result.operationName,
          isDone: false,
          state: 'running'
        };
        this.startingExport = false;
        this.scheduleExportPoll();
      },
      error: error => {
        this.trainingError = this.getErrorMessage(error, 'Unable to start the data export. Rankings were not generated.');
        this.startingExport = false;
        this.awaitingExportForRanking = false;
        this.clearPendingExport();
      }
    });
  }

  private refreshStatus() {
    if (!this.operationName || this.loadingStatus || this.status?.isDone) return;

    this.loadingStatus = true;
    this.salesService.getOpportunityExportStatus(this.operationName).subscribe({
      next: status => {
        this.status = status;
        this.loadingStatus = false;
        if (status.isDone) {
          this.clearExportPoll();
          if (this.awaitingExportForRanking) {
            this.awaitingExportForRanking = false;
            this.clearPendingExport();
            if (status.state === 'succeeded') {
              this.startTrainingJob();
            } else {
              this.trainingError = status.error || `Data export ${status.state}. Rankings were not generated.`;
            }
          }
        } else {
          this.scheduleExportPoll();
        }
      },
      error: error => {
        this.trainingError = this.getErrorMessage(error, 'Unable to retrieve the export status.');
        this.loadingStatus = false;
        if (error.status === 400 || error.status === 404) {
          this.clearExportPoll();
          this.clearPendingExport();
          this.awaitingExportForRanking = false;
        } else {
          this.scheduleExportPoll();
        }
      }
    });
  }

  private startRetentionTraining() {
    if (this.isGenerationInProgress) return;

    this.clearTrainingPoll();
    this.trainingJobName = '';
    this.trainingStatus = null;
    this.trainingError = '';
    localStorage.removeItem('retentionTrainingJobName');
    this.startExportForRanking();
  }

  private startTrainingJob() {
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

  private clearPendingExport() {
    localStorage.removeItem('rankingExportPending');
    localStorage.removeItem('rankingExportOperationName');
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
