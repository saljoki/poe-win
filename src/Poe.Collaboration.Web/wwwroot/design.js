// The page has three designs: one document, one controller, one stylesheet each. This classic script runs while the head is
// parsed, so the page never shows another design first. The browser keeps the design's name and nothing else.
(() => {
  const KEY = 'poe.design', DESIGNS = ['side-by-side', 'native', 'ledger'];
  const known = name => DESIGNS.includes(name) ? name : DESIGNS[0];
  const saved = () => { try { return known(localStorage.getItem(KEY)); } catch { return DESIGNS[0]; } };
  function apply(name) {
    document.documentElement.dataset.design = name;
    for (const sheet of document.querySelectorAll('link[data-design]')) sheet.media = sheet.dataset.design === name ? 'all' : 'not all';
  }
  const first = saved();
  apply(first);
  document.addEventListener('DOMContentLoaded', () => {
    const choice = document.getElementById('design');
    choice.value = first;
    choice.addEventListener('change', () => {
      const name = known(choice.value);
      apply(name);
      document.dispatchEvent(new Event('poe-design'));
      // Without storage the choice lasts until the page is closed.
      try { localStorage.setItem(KEY, name); } catch { }
    });
  });
})();
