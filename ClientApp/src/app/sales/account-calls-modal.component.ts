import { CommonModule } from '@angular/common';
import { Component, EventEmitter, HostListener, Input, Output } from '@angular/core';
import { SalesCall } from '../shared/models';
import { formatSalesCallDate } from './sales-date-format';

@Component({
  selector: 'app-account-calls-modal',
  standalone: true,
  imports: [CommonModule],
  templateUrl: './account-calls-modal.component.html',
  styleUrl: './account-calls-modal.component.css'
})
export class AccountCallsModalComponent {
  @Input() accountName = '';
  @Input() calls: SalesCall[] = [];
  @Input() loading = false;
  @Input() error = '';
  @Input() callDetailsOpen = false;
  @Input() isAdmin = false;
  @Input() isProspect: (call: SalesCall) => boolean = () => false;
  @Input() repDisplayName: (name?: string, email?: string) => string = (name, email) => name || email || '—';

  @Output() closed = new EventEmitter<void>();
  @Output() callSelected = new EventEmitter<SalesCall>();
  @Output() deleteRequested = new EventEmitter<SalesCall>();

  @HostListener('document:keydown.escape')
  onEscape() {
    if (!this.callDetailsOpen) this.closed.emit();
  }

  formatCallDate(dateString?: string): string {
    return formatSalesCallDate(dateString);
  }

  onCallKeydown(event: KeyboardEvent, call: SalesCall) {
    if (event.key === 'Enter' || event.key === ' ') {
      event.preventDefault();
      this.callSelected.emit(call);
    }
  }
}
