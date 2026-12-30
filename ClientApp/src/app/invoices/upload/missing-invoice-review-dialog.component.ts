import { CommonModule } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { AfterViewInit, Component, ElementRef, EventEmitter, Input, OnChanges, OnDestroy, Output, SimpleChanges, ViewChild, inject } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Subscription } from 'rxjs';
import { InvoiceImageService } from '../invoice-image.service';

@Component({
  selector: 'app-missing-invoice-review-dialog',
  standalone: true,
  imports: [CommonModule, FormsModule],
  templateUrl: './missing-invoice-review-dialog.component.html',
  styleUrls: ['./missing-invoice-review-dialog.component.css']
})
export class MissingInvoiceReviewDialogComponent implements AfterViewInit, OnChanges, OnDestroy {
  private readonly http = inject(HttpClient);
  private readonly invoiceImageService = inject(InvoiceImageService);

  @Input() storeNumber = 0;
  @Input() invoiceKeys: string[] = [];
  @Output() closed = new EventEmitter<void>();
  @Output() changed = new EventEmitter<void>();
  @ViewChild('reviewDialog') private reviewDialog!: ElementRef<HTMLDialogElement>;

  reviewKeys: string[] = [];
  selectedInvoiceKey: string | null = null;
  replacementInvoiceNumber = '';
  pageIndices: number[] = [1];
  selectedPage = 1;
  imageUrl = '';
  imageLoading = false;
  lookupError = '';
  imageError = '';
  actionError = '';
  saving = false;
  deleting = false;

  private lookupRequest: Subscription | null = null;
  private imageRequest: Subscription | null = null;

  ngAfterViewInit() {
    this.reviewDialog.nativeElement.showModal();
  }

  ngOnChanges(changes: SimpleChanges) {
    if (!changes['invoiceKeys']) return;

    const previousKey = this.selectedInvoiceKey;
    const previousIndex = previousKey ? this.reviewKeys.indexOf(previousKey) : -1;
    this.reviewKeys = [...this.invoiceKeys];

    if (!previousKey || this.reviewKeys.includes(previousKey)) return;
    if (!this.reviewKeys.length) {
      this.resetSelection();
      return;
    }

    const nextIndex = Math.min(Math.max(previousIndex, 0), this.reviewKeys.length - 1);
    this.selectInvoice(this.reviewKeys[nextIndex]);
  }

  ngOnDestroy() {
    this.clearPreview();
    this.lookupRequest?.unsubscribe();
  }

  selectInvoice(invoiceKey: string) {
    this.clearPreview();
    this.lookupRequest?.unsubscribe();
    this.selectedInvoiceKey = invoiceKey;
    this.replacementInvoiceNumber = invoiceKey;
    this.pageIndices = [1];
    this.selectedPage = 1;
    this.lookupError = '';
    this.imageError = '';
    this.actionError = '';
    this.imageLoading = true;

    this.lookupRequest = this.invoiceImageService.lookup(invoiceKey, this.storeNumber).subscribe({
      next: lookup => {
        if (this.selectedInvoiceKey !== invoiceKey) return;
        const pages = lookup.pages?.map(page => page.pageIndex).sort((a, b) => a - b);
        this.pageIndices = pages?.length
          ? pages
          : Array.from({ length: Math.max(lookup.totalPages || 1, 1) }, (_, index) => index + 1);
        this.selectedPage = this.pageIndices[0];
        this.loadSelectedPage();
      },
      error: error => {
        if (this.selectedInvoiceKey !== invoiceKey) return;
        this.imageLoading = false;
        this.lookupError = error.error?.message || 'Unable to load image pages for this invoice key.';
      }
    });
  }

  loadSelectedPage() {
    if (!this.selectedInvoiceKey) return;
    this.imageRequest?.unsubscribe();
    this.releaseImageUrl();
    this.imageLoading = true;
    this.imageError = '';
    const invoiceKey = this.selectedInvoiceKey;
    const page = this.selectedPage;
    const url = this.invoiceImageService.pageUrl(invoiceKey, this.storeNumber, page);

    this.imageRequest = this.invoiceImageService.loadPage(url).subscribe({
      next: image => {
        if (this.selectedInvoiceKey !== invoiceKey || this.selectedPage !== page) return;
        this.imageUrl = URL.createObjectURL(image);
        this.imageLoading = false;
      },
      error: error => {
        if (this.selectedInvoiceKey !== invoiceKey || this.selectedPage !== page) return;
        this.imageLoading = false;
        this.imageError = error.status === 404
          ? `No image is available for page ${page}.`
          : 'Unable to load this invoice image.';
      }
    });
  }

  retryImage() {
    if (this.lookupError) {
      const invoiceKey = this.selectedInvoiceKey;
      if (invoiceKey) this.selectInvoice(invoiceKey);
      return;
    }

    this.loadSelectedPage();
  }

  saveInvoiceNumber(event?: Event) {
    event?.preventDefault();
    const currentInvoiceKey = this.selectedInvoiceKey;
    const replacement = this.replacementInvoiceNumber.trim();
    if (!currentInvoiceKey || this.saving || this.deleting) return;
    if (!replacement) {
      this.actionError = 'Enter the corrected invoice number before saving.';
      return;
    }
    if (replacement === currentInvoiceKey.trim()) {
      this.actionError = 'Enter a different invoice number before saving.';
      return;
    }

    this.saving = true;
    this.actionError = '';
    this.http.post('/api/invoice-images/reassign', {
      storeNumber: this.storeNumber,
      currentInvoiceNumber: currentInvoiceKey,
      newInvoiceNumber: replacement
    }).subscribe({
      next: () => {
        this.saving = false;
        this.advanceAfterResolution();
      },
      error: error => {
        this.saving = false;
        this.actionError = error.error?.message || 'Unable to update the invoice number for this image.';
      }
    });
  }

  deleteSelectedImages() {
    const currentInvoiceKey = this.selectedInvoiceKey;
    if (!currentInvoiceKey || this.saving || this.deleting) return;
    if (!confirm(`Delete all images for invoice ${currentInvoiceKey}?`)) return;

    this.deleting = true;
    this.actionError = '';
    this.http.delete(`/api/invoice-images/${this.storeNumber}/${encodeURIComponent(currentInvoiceKey)}`).subscribe({
      next: () => {
        this.deleting = false;
        this.advanceAfterResolution();
      },
      error: error => {
        this.deleting = false;
        this.actionError = error.error?.message || 'Unable to delete the selected invoice images.';
      }
    });
  }

  backToList() {
    this.resetSelection();
  }

  close() {
    const dialog = this.reviewDialog.nativeElement;
    if (dialog.open) dialog.close();
  }

  onDialogClosed() {
    this.closed.emit();
  }

  private advanceAfterResolution() {
    const currentIndex = this.selectedInvoiceKey
      ? this.reviewKeys.indexOf(this.selectedInvoiceKey)
      : -1;
    this.reviewKeys = this.reviewKeys.filter(key => key !== this.selectedInvoiceKey);
    this.changed.emit();

    if (!this.reviewKeys.length) {
      this.close();
      return;
    }

    const nextIndex = Math.min(Math.max(currentIndex, 0), this.reviewKeys.length - 1);
    this.selectInvoice(this.reviewKeys[nextIndex]);
  }

  private resetSelection() {
    this.clearPreview();
    this.lookupRequest?.unsubscribe();
    this.lookupRequest = null;
    this.selectedInvoiceKey = null;
    this.replacementInvoiceNumber = '';
    this.pageIndices = [1];
    this.selectedPage = 1;
    this.lookupError = '';
    this.imageError = '';
    this.actionError = '';
  }

  private clearPreview() {
    this.imageRequest?.unsubscribe();
    this.imageRequest = null;
    this.releaseImageUrl();
    this.imageLoading = false;
  }

  private releaseImageUrl() {
    if (this.imageUrl) URL.revokeObjectURL(this.imageUrl);
    this.imageUrl = '';
  }
}
