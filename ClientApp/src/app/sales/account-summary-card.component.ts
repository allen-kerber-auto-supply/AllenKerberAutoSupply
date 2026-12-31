import { CommonModule } from '@angular/common';
import { Component, EventEmitter, Input, Output } from '@angular/core';
import { AccountSummary } from '../shared/models';

@Component({
  selector: 'app-account-summary-card',
  standalone: true,
  imports: [CommonModule],
  templateUrl: './account-summary-card.component.html',
  styleUrl: './account-summary-card.component.css'
})
export class AccountSummaryCardComponent {
  @Input() summary!: AccountSummary;
  @Output() selected = new EventEmitter<AccountSummary>();

  onKeydown(event: KeyboardEvent) {
    if (event.key === 'Enter' || event.key === ' ') {
      event.preventDefault();
      this.selected.emit(this.summary);
    }
  }
}
