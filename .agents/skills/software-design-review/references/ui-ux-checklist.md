# UI/UX Design Review Checklist

Mark inapplicable items `N/A` with justification (e.g., API-only service). Report every failed item with `file:line` evidence and severity.

## 1. Accessibility (WCAG 2.1 AA)
- [ ] Semantic HTML elements used (`<button>`, `<nav>`, `<main>`, `<label for=...>`) instead of clickable `<div>`/`<span>`.
- [ ] Every interactive element is keyboard-reachable via `Tab`, activates via `Enter`/`Space`, and shows a visible focus ring (no `outline: none` without replacement).
- [ ] Dialogs/modals trap focus while open, close on `Escape`, and restore focus to the trigger on close.
- [ ] Text and UI control contrast meets ≥ 4.5:1 (normal text) and ≥ 3:1 (large text / icons / focus indicators).
- [ ] Images have meaningful `alt` text; decorative icons use `aria-hidden="true"`.
- [ ] Form errors are programmatically associated (`aria-describedby` / `aria-invalid`) and announced (`role="alert"` or `aria-live="polite"`).
- [ ] Information is never conveyed by color alone (pair status colors with text labels or icons).
- [ ] Animations honor `prefers-reduced-motion: reduce`.

## 2. Responsive Layout & Viewport Handling
- [ ] Layout works cleanly at `375px` (mobile), `768px` (tablet), and `1280px+` (desktop) without horizontal overflow.
- [ ] Touch targets on mobile are at least `44×44px` (or adequately spaced).
- [ ] Tables/wide content scroll inside a dedicated container (`overflow-x: auto`) rather than breaking the page shell.
- [ ] Viewport `<meta name="viewport" content="width=device-width, initial-scale=1">` is present and zoom is NOT disabled (`user-scalable=no` absent).
- [ ] Long user-supplied strings wrap/truncate gracefully (`overflow-wrap: anywhere` / `text-overflow: ellipsis`).

## 3. States: Loading, Empty, Error, Success
- [ ] **Loading**: asynchronous fetches show a skeleton/spinner and prevent duplicate submits (`disabled` / `aria-busy="true"`).
- [ ] **Empty**: zero-item lists render a helpful empty state with a primary next action (never a blank screen).
- [ ] **Error**: failed API calls display a human-readable message + retry action (never swallow errors silently or show raw stack traces).
- [ ] **Partial/Offline**: optimistic updates roll back cleanly on failure and surface the error.
- [ ] **Success**: destructive actions require confirmation or offer undo; save actions provide clear confirmation feedback.

## 4. Forms & Validation
- [ ] Labels remain visible above/beside inputs (do not rely solely on `placeholder` text).
- [ ] Client-side validation mirrors server rules AND displays server field-level errors inline.
- [ ] Submit failures preserve user-entered values (never wipe the form).
- [ ] Proper input `type` and `autocomplete` attributes set (`email`, `password`, `current-password`, `new-password`).

## 5. Localization & Readability (when multi-language)
- [ ] UI strings are externalized (not concatenated mid-sentence) and accommodate 30–40% text expansion (e.g., Vietnamese/German).
- [ ] Dates, numbers, and currencies use `Intl` / locale-aware formatters rather than hardcoded strings.
- [ ] Print styles (`@media print`) exist when pages are intended as shareable reports.
