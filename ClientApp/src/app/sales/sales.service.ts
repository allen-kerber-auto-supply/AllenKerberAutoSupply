import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import {
  NotRiskyFeedbackRequest,
  OpportunityExportAccepted,
  OpportunityExportStatus,
  PagedAccountSummaries,
  PagedSalesCalls,
  RetentionTrainingAccepted,
  RetentionTrainingStatus,
  SalesCall,
  SalesCustomer
} from '../shared/models';

@Injectable({ providedIn: 'root' })
export class SalesService {
  private readonly http = inject(HttpClient);

  getReps() {
    return this.http.get<any[]>('/api/sales/reps');
  }

  getCustomers() {
    return this.http.get<any[]>('/api/sales/customers');
  }

  getUnassignedCustomers() {
    return this.http.get<any[]>('/api/sales/customers/unassigned');
  }

  getUpcomingCalls(params: Record<string, string> = {}) {
    return this.http.get<SalesCall[]>('/api/sales/calls/upcoming', { params });
  }

  getCallsByAccount(accountName: string, salesRepEmail = '') {
    const params: Record<string, string> = { accountName };
    if (salesRepEmail) params['salesRepEmail'] = salesRepEmail;
    return this.http.get<SalesCall[]>('/api/sales/calls/by-account', { params });
  }

  createCall(call: SalesCall) {
    return this.http.post<SalesCall>('/api/sales/calls', call);
  }

  updateCall(callId: number, call: SalesCall) {
    return this.http.put(`/api/sales/calls/${callId}`, call);
  }

  deleteCall(callId: number) {
    return this.http.delete(`/api/sales/calls/${callId}`);
  }

  getCalls(params: Record<string, string> = {}) {
    return this.http.get<PagedSalesCalls>('/api/sales/calls', { params });
  }

  getAccountSummaries(params: Record<string, string> = {}) {
    return this.http.get<PagedAccountSummaries>('/api/sales/calls/summary-by-account', { params });
  }

  startOpportunityExport() {
    return this.http.post<OpportunityExportAccepted>('/api/opportunities/exports', {});
  }

  getOpportunityExportStatus(operationName: string) {
    return this.http.get<OpportunityExportStatus>('/api/opportunities/exports/status', {
      params: { operationName }
    });
  }

  startRetentionTraining() {
    return this.http.post<RetentionTrainingAccepted>('/api/opportunities/trainings', {});
  }

  getRetentionTrainingStatus(jobName: string) {
    return this.http.get<RetentionTrainingStatus>('/api/opportunities/trainings/status', {
      params: { jobName }
    });
  }

  recordNotRiskyFeedback(request: NotRiskyFeedbackRequest) {
    return this.http.post<void>('/api/opportunities/feedback/not-risky', request);
  }

  addRep(repName: string, repEmail: string) {
    return this.http.post('/api/sales/reps', { repName, repEmail });
  }

  deleteRep(email: string) {
    return this.http.delete(`/api/sales/reps/${encodeURIComponent(email)}`);
  }

  assignCustomer(customerName: string, repEmail: string) {
    return this.http.post('/api/sales/assignments', { customerName, repEmail });
  }

  addCustomer(customer: Pick<SalesCustomer, 'customerName' | 'contactName' | 'contactPhone'>) {
    return this.http.post('/api/sales/customers', {
      customerName: customer.customerName,
      contactName: customer.contactName || '',
      contactPhone: customer.contactPhone || ''
    });
  }

  updateCustomer(customer: Pick<SalesCustomer, 'customerNumber' | 'customerName' | 'contactName' | 'contactPhone'>) {
    return this.http.put(`/api/sales/customers/${customer.customerNumber}`, {
      customerName: customer.customerName,
      contactName: customer.contactName || '',
      contactPhone: customer.contactPhone || ''
    });
  }

  mergeCustomers(survivingCustomerNumber: number, duplicateCustomerNumber: number) {
    return this.http.post('/api/sales/customers/merge', { survivingCustomerNumber, duplicateCustomerNumber });
  }

  unassignCustomer(customerName: string, repEmail: string) {
    return this.http.delete('/api/sales/assignments', { body: { customerName, repEmail } });
  }
}
