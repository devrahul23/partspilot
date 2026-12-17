import { Component, HostListener, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { NavigationCancel, NavigationEnd, NavigationError, NavigationStart, Router, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { AuthService } from './core/services/auth.service';
import { EbayStatusService } from './core/services/ebay-status.service';
import { ThemeService } from './core/services/theme.service';
import { ToastService } from './core/services/toast.service';
import { ConfirmDialogService, LightboxService, LoadingBarService } from './core/services/ui-ux.service';

interface CommandAction {
  label: string;
  hint: string;
  route: string;
}

@Component({
  selector: 'app-root',
  standalone: true,
  imports: [RouterOutlet, RouterLink, RouterLinkActive, FormsModule],
  templateUrl: './app.html',
  styleUrl: './app.scss'
})
export class App {
  readonly auth = inject(AuthService);
  readonly ebayStatus = inject(EbayStatusService);
  readonly theme = inject(ThemeService);
  readonly toast = inject(ToastService);
  readonly loadingBar = inject(LoadingBarService);
  readonly confirmDialog = inject(ConfirmDialogService);
  readonly lightbox = inject(LightboxService);
  private readonly router = inject(Router);

  quickQuery = signal('');
  paletteOpen = signal(false);
  paletteFilter = signal('');
  signOutConfirmOpen = signal(false);
  signingOut = signal(false);
  mobileNavOpen = signal(false);
  sidebarCollapsed = signal(this.readCollapsedPref());
  isOffline = signal(typeof navigator !== 'undefined' ? !navigator.onLine : false);

  constructor() {
    this.router.events.subscribe(ev => {
      if (ev instanceof NavigationStart) {
        this.loadingBar.start();
      } else if (ev instanceof NavigationEnd || ev instanceof NavigationCancel || ev instanceof NavigationError) {
        this.loadingBar.end();
      }
    });
  }

  private readCollapsedPref(): boolean {
    try {
      return localStorage.getItem('ebay_mgr_sidebar_collapsed') === '1';
    } catch {
      return false;
    }
  }

  toggleDrawer(): void {
    if (typeof window !== 'undefined' && window.innerWidth <= 960) {
      this.mobileNavOpen.update(v => !v);
      return;
    }
    this.sidebarCollapsed.update(v => {
      const next = !v;
      try {
        localStorage.setItem('ebay_mgr_sidebar_collapsed', next ? '1' : '0');
      } catch {
        // ignore storage restrictions
      }
      return next;
    });
  }

  private readonly commands: CommandAction[] = [
    { label: 'Dashboard Overview', hint: 'Home', route: '/overview' },
    { label: 'Active Listings', hint: 'Live catalog + Quick Edit', route: '/listings/active' },
    { label: 'Ended Listings', hint: 'Relist Preview & Approval', route: '/listings/ended' },
    { label: 'Add Product (Single Listing)', hint: 'Create from UI', route: '/listings/new' },
    { label: 'Bulk CSV / Excel Studio', hint: 'List & Delist (.csv / .xlsx)', route: '/imports' },
    { label: 'Orders & Sold Parts', hint: 'eBay sales + ship-by dates', route: '/orders' },
    { label: 'Inventory Stock CSV', hint: 'Fail-closed stock', route: '/inventory-csv' },
    { label: 'Operations & Audit Log', hint: 'Cancel + Reconcile', route: '/operations' },
    { label: 'eBay Account Connection', hint: 'OAuth link', route: '/ebay-connection' },
    { label: 'Workspace Settings', hint: 'Export & Delete', route: '/settings' }
  ];

  readonly filteredCommands = computed(() => {
    const q = this.paletteFilter().trim().toLowerCase();
    if (!q) return this.commands;
    return this.commands.filter(c =>
      c.label.toLowerCase().includes(q) || c.hint.toLowerCase().includes(q)
    );
  });

  readonly userInitials = computed(() => {
    const email = this.auth.session()?.email ?? 'P';
    return email.slice(0, 2).toUpperCase();
  });

  @HostListener('window:keydown', ['$event'])
  onKeyDown(event: KeyboardEvent): void {
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
      if (!this.auth.isAuthenticated()) return;
      event.preventDefault();
      this.paletteFilter.set('');
      this.paletteOpen.update(v => !v);
    } else if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'b') {
      if (!this.auth.isAuthenticated()) return;
      event.preventDefault();
      this.toggleDrawer();
    } else if (event.key === 'Escape' && this.lightbox.state()) {
      this.lightbox.close();
    } else if (event.key === 'ArrowRight' && this.lightbox.state()) {
      this.lightbox.next();
    } else if (event.key === 'ArrowLeft' && this.lightbox.state()) {
      this.lightbox.prev();
    } else if (event.key === 'Escape' && this.confirmDialog.state()) {
      this.confirmDialog.resolve(false);
    } else if (event.key === 'Escape' && this.signOutConfirmOpen()) {
      this.signOutConfirmOpen.set(false);
    } else if (event.key === 'Escape' && this.mobileNavOpen()) {
      this.mobileNavOpen.set(false);
    } else if (event.key === 'Escape' && this.paletteOpen()) {
      this.paletteOpen.set(false);
    }
  }

  @HostListener('window:online')
  onOnline(): void {
    this.isOffline.set(false);
    this.toast.show('ok', 'Back online', 'Connection restored.');
  }

  @HostListener('window:offline')
  onOffline(): void {
    this.isOffline.set(true);
  }

  @HostListener('document:click', ['$event'])
  onDocumentClick(event: MouseEvent): void {
    const target = event.target as HTMLElement | null;
    const chip = target?.closest('.code-chip') as HTMLElement | null;
    if (!chip) return;
    const text = (chip.textContent ?? '').trim();
    if (!text || text === '—' || text === '-') return;
    if (typeof navigator !== 'undefined' && navigator.clipboard?.writeText) {
      event.stopPropagation();
      void navigator.clipboard.writeText(text).then(() => {
        this.toast.show('info', 'Copied', text);
      }).catch(() => {});
    }
  }

  closeMobileNav(): void {
    this.mobileNavOpen.set(false);
  }

  requestSignOut(): void {
    this.signOutConfirmOpen.set(true);
  }

  cancelSignOut(): void {
    if (this.signingOut()) return;
    this.signOutConfirmOpen.set(false);
  }

  async confirmSignOut(): Promise<void> {
    this.signingOut.set(true);
    try {
      await this.auth.logout();
    } finally {
      this.signingOut.set(false);
      this.signOutConfirmOpen.set(false);
    }
  }

  onQuickSearch(): void {
    const q = this.quickQuery().trim();
    void this.router.navigate(['/listings/active'], { queryParams: q ? { q } : {} });
  }

  jumpTo(route: string): void {
    this.paletteOpen.set(false);
    void this.router.navigateByUrl(route);
  }
}
