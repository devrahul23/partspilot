import { Injectable, signal } from '@angular/core';
import { FitmentEntryDto, FitmentTemplate } from '../models/relister.models';

const STORAGE_KEY = 'ebay_manager_fitment_templates_v1';

@Injectable({ providedIn: 'root' })
export class FitmentTemplatesService {
  readonly templates = signal<FitmentTemplate[]>(this.loadFromStorage());

  saveTemplate(name: string, vehicles: FitmentEntryDto[], donorVin?: string): FitmentTemplate {
    const cleanName = name.trim() || 'Donor Vehicle Set';
    const cleaned = vehicles
      .filter(v => v.year?.trim() && v.make?.trim() && v.model?.trim())
      .map(v => ({
        year: v.year.trim(),
        make: v.make.trim(),
        model: v.model.trim(),
        trim: v.trim?.trim() || '',
        engine: v.engine?.trim() || '',
        notes: v.notes?.trim() || ''
      }));

    const entry: FitmentTemplate = {
      id: `${Date.now()}_${Math.random().toString(36).slice(2, 7)}`,
      name: cleanName,
      donorVin: donorVin?.trim() || undefined,
      vehicles: cleaned,
      savedAt: new Date().toISOString()
    };

    const next = [entry, ...this.templates().filter(t => t.name.toLowerCase() !== cleanName.toLowerCase())].slice(0, 50);
    this.templates.set(next);
    this.persist(next);
    return entry;
  }

  deleteTemplate(id: string): void {
    const next = this.templates().filter(t => t.id !== id);
    this.templates.set(next);
    this.persist(next);
  }

  private loadFromStorage(): FitmentTemplate[] {
    try {
      const raw = localStorage.getItem(STORAGE_KEY);
      if (!raw) return [];
      const parsed = JSON.parse(raw);
      return Array.isArray(parsed) ? parsed : [];
    } catch {
      return [];
    }
  }

  private persist(list: FitmentTemplate[]): void {
    try {
      localStorage.setItem(STORAGE_KEY, JSON.stringify(list));
    } catch {
      // Ignore storage quota issues
    }
  }
}
