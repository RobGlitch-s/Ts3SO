// Standard gamepads use the launcher's ordinary focus, click and change handlers.
(() => {
  if (typeof navigator.getGamepads !== 'function') return;

  const previous = new Map();
  let frame = 0;

  function direction(pad, last) {
    for (const [index, name] of [[12, 'up'], [13, 'down'], [14, 'left'], [15, 'right']]) {
      if (pad.buttons[index]?.pressed) return name;
    }
    const [x = 0, y = 0] = pad.axes;
    const axes = { left: -x, right: x, up: -y, down: y };
    // The lower release threshold prevents a hovering stick from stepping twice.
    if (last && axes[last] > 0.4) return last;
    const name = Math.abs(x) > Math.abs(y) ? (x < 0 ? 'left' : 'right') : (y < 0 ? 'up' : 'down');
    return axes[name] > 0.65 ? name : '';
  }

  function controlsIn(scope) {
    return Array.from(scope.querySelectorAll('button, input, select, textarea, a[href], [tabindex]'))
      .filter(el => (el.tabIndex >= 0 || el.getAttribute('role') === 'tab') &&
        !el.matches(':disabled, [aria-disabled="true"]') &&
        !el.closest('[hidden], [inert]') && el.getClientRects().length &&
        getComputedStyle(el).visibility === 'visible');
  }

  function moveSelection(select, step) {
    for (let i = select.selectedIndex + step; i >= 0 && i < select.options.length; i += step) {
      const option = select.options[i];
      if (option.matches(':disabled') || option.closest('[hidden]')) continue;
      select.selectedIndex = i;
      changed(select);
      break;
    }
  }

  function changed(control) {
    control.dispatchEvent(new Event('input', { bubbles: true }));
    control.dispatchEvent(new Event('change', { bubbles: true }));
  }

  function handle(action) {
    const modal = document.querySelector('dialog[open]');
    if (action === 'back') {
      modal?.querySelector('#btn-close-modal')?.click();
      return;
    }
    const controls = controlsIn(modal || document);
    if (!controls.length) return;
    const index = controls.indexOf(document.activeElement);
    const step = action === 'left' || action === 'up' ? -1 : 1;
    if (index < 0) {
      controls[step < 0 ? controls.length - 1 : 0].focus();
      return;
    }
    const control = controls[index];
    if (action === 'left' || action === 'right') {
      if (control.tagName === 'SELECT') {
        moveSelection(control, step);
        return;
      }
      if (control.matches('input[type=number]') && !control.readOnly) {
        const oldValue = control.value;
        if (step < 0) control.stepDown();
        else control.stepUp();
        if (control.value !== oldValue) changed(control);
        return;
      }
    }
    if (action === 'accept' && control.tagName !== 'SELECT') {
      control.click();
      return;
    }
    controls[(index + step + controls.length) % controls.length].focus();
  }

  function poll() {
    frame = 0;
    if (document.hidden || !document.hasFocus()) return;
    let pads;
    try {
      pads = Array.from(navigator.getGamepads()).filter(p => p?.connected && p.mapping === 'standard');
    } catch {
      return; // A browser may disable gamepads via its permissions policy.
    }
    let action = '';
    for (const pad of pads) {
      const old = previous.get(pad.index);
      const next = {
        id: pad.id, direction: direction(pad, old?.direction),
        accept: !!pad.buttons[0]?.pressed, back: !!pad.buttons[1]?.pressed,
      };
      previous.set(pad.index, next);
      // A connection or focus return samples any already-held buttons first.
      if (action || !old || old.id !== pad.id) continue;
      if (next.back && !old.back) action = 'back';
      else if (next.direction && next.direction !== old.direction) action = next.direction;
      else if (next.accept && !old.accept) action = 'accept';
    }
    if (action) {
      document.documentElement.setAttribute('data-gamepad-input', '');
      handle(action);
    }
    if (pads.length) wake();
  }

  function wake() {
    if (!frame) frame = requestAnimationFrame(poll);
  }

  function reset() {
    previous.clear();
    cancelAnimationFrame(frame);
    frame = 0;
  }

  for (const type of ['keydown', 'pointerdown']) {
    document.addEventListener(type, () => document.documentElement.removeAttribute('data-gamepad-input'), true);
  }
  window.addEventListener('gamepadconnected', wake);
  window.addEventListener('gamepaddisconnected', event => previous.delete(event.gamepad.index));
  window.addEventListener('focus', wake);
  window.addEventListener('blur', reset);
  document.addEventListener('visibilitychange', () => document.hidden ? reset() : wake());
  wake();
})();
