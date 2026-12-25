/**
 * Centralized total calculation for Offers & Sales.
 *
 * Business rule (sequential):
 *   Subtotal  →  Discount  →  TVA (on afterDiscount)  →  Fiscal Stamp (added last)
 *
 * Tax is always applied to the balance AFTER discount, never on the raw subtotal.
 */

export interface TotalCalculationInput {
  /** Items subtotal (sum of item totalPrice). Falls back to `amount` when items are empty. */
  subtotal: number;
  discount?: number;
  discountType?: 'percentage' | 'fixed' | string;
  tax?: number;
  taxType?: 'percentage' | 'fixed' | string;
  fiscalStamp?: number;
  /** Optional shipping cost (sales only) */
  shippingCost?: number;
}

export interface TotalCalculationResult {
  subtotal: number;
  discountAmount: number;
  afterDiscount: number;
  taxAmount: number;
  fiscalStamp: number;
  shippingCost: number;
  total: number;
}

/**
 * Round to 2 decimal places, half away from zero — the exact JS mirror of the
 * backend's `Math.Round(value, 2, MidpointRounding.AwayFromZero)`
 * (SaleTotalsCalculator.Round). The `Number.EPSILON` scale-up avoids binary
 * float artefacts (e.g. 1.005) rounding the wrong way.
 */
function round2(value: number): number {
  if (!Number.isFinite(value)) return 0;
  const sign = value < 0 ? -1 : 1;
  const abs = Math.abs(value);
  return sign * Math.round((abs + Number.EPSILON) * 100) / 100;
}

const isPercentage = (type?: string): boolean =>
  (type ?? '').toLowerCase() === 'percentage';

export function calculateDocumentTotal(input: TotalCalculationInput): TotalCalculationResult {
  // Mirror of SaleTotalsCalculator.Compute — per-step rounding, discount clamp.
  const subtotal = round2(input.subtotal || 0);

  // 1. Discount (clamped so it can never exceed the subtotal / go negative)
  const d = input.discount ?? 0;
  let discountAmount = 0;
  if (d > 0) {
    discountAmount = isPercentage(input.discountType) ? subtotal * (d / 100) : d;
  }
  discountAmount = round2(Math.min(discountAmount, subtotal));

  const afterDiscount = round2(subtotal - discountAmount);

  // 2. Tax (applied on afterDiscount)
  const t = input.tax ?? 0;
  let taxAmount = 0;
  if (t > 0) {
    taxAmount = isPercentage(input.taxType) ? afterDiscount * (t / 100) : t;
  }
  taxAmount = round2(taxAmount);

  // 3. Fiscal stamp + shipping (shipping is a frontend-only, sales-only extra)
  const fiscalStamp = round2(input.fiscalStamp ?? 0);
  const shippingCost = round2(input.shippingCost ?? 0);

  const total = round2(afterDiscount + taxAmount + fiscalStamp + shippingCost);

  return { subtotal, discountAmount, afterDiscount, taxAmount, fiscalStamp, shippingCost, total };
}

/**
 * Convenience: compute total from a Sale / Offer entity object.
 * Works with any object that has items[], discount, taxes, fiscalStamp, etc.
 */
export function calculateEntityTotal(entity: {
  items?: { totalPrice?: number; quantity?: number; unitPrice?: number }[];
  amount?: number;
  totalAmount?: number;
  discount?: number;
  discountType?: string;
  taxes?: number;
  taxType?: string;
  fiscalStamp?: number;
  shippingCost?: number;
}): TotalCalculationResult {
  let subtotal = 0;
  if (entity.items && entity.items.length > 0) {
    subtotal = entity.items.reduce((sum, item) => sum + (item.totalPrice ?? (item.quantity ?? 0) * (item.unitPrice ?? 0)), 0);
  } else {
    subtotal = entity.amount ?? 0;
  }

  return calculateDocumentTotal({
    subtotal,
    discount: entity.discount,
    discountType: entity.discountType as 'percentage' | 'fixed' | undefined,
    tax: entity.taxes,
    taxType: entity.taxType as 'percentage' | 'fixed' | undefined,
    fiscalStamp: entity.fiscalStamp,
    shippingCost: entity.shippingCost,
  });
}
