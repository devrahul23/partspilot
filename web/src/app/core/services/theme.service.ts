import { Injectable, signal } from '@angular/core';

export type UiTheme = 'light' | 'dark';

@Injectable({ providedIn: 'root' })
export class ThemeService {
  private static readonly StorageKey = 'relister_ui_theme';
  private readonly themeSignal = signal<UiTheme>(this.readInitial());
  readonly theme = this.themeSignal.asReadonly();

  constructor() {
    this.apply(this.themeSignal());
  }

  toggle(): void {
    const next: UiTheme = this.themeSignal() === 'light' ? 'dark' : 'light';
    this.themeSignal.set(next);
    this.apply(next);
    try {
      localStorage.setItem(ThemeService.StorageKey, next);
    } catch {
      // Ignore storage errors in private contexts
    }
  }

  private readInitial(): UiTheme {
    try {
      const saved = localStorage.getItem(ThemeService.StorageKey);
      if (saved === 'dark' || saved === 'light') return saved;
    } catch {
      // Default to crisp light
    }
    return 'light';
  }

  private apply(theme: UiTheme): void {
    if (typeof document !== 'undefined') {
      document.documentElement.setAttribute('data-theme', theme);
    }
  }
}
