(() => {
  const key = "xin-web-appearance";
  const system = window.matchMedia("(prefers-color-scheme: dark)");
  let preference = "system";
  let select;

  function normalisePreference(saved) {
    return saved === "dark" || saved === "light" ? saved : "system";
  }

  try { preference = normalisePreference(localStorage.getItem(key)); } catch {}

  function apply() {
    document.documentElement.dataset.theme =
      preference === "system" ? (system.matches ? "dark" : "light") : preference;
    if (select) select.value = preference;
  }
  apply();
  system.addEventListener("change", apply);

  window.addEventListener("storage", (event) => {
    if (event.key !== key && event.key !== null) return;
    try {
      if (event.storageArea !== localStorage) return;
      preference = normalisePreference(localStorage.getItem(key));
    } catch {
      return;
    }
    apply();
  });

  document.addEventListener("DOMContentLoaded", () => {
    select = document.querySelector("#appearance");
    if (!select) return;
    select.value = preference;
    select.addEventListener("change", () => {
      preference = select.value;
      apply();
      try { localStorage.setItem(key, preference); } catch {}
    });
  });
})();
