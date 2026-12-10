(() => {
  const key = "xin-web-appearance";
  const system = window.matchMedia("(prefers-color-scheme: dark)");
  let preference = "system";
  try {
    const saved = localStorage.getItem(key);
    if (saved === "dark" || saved === "light") preference = saved;
  } catch {}
  function apply() {
    document.documentElement.dataset.theme =
      preference === "system" ? (system.matches ? "dark" : "light") : preference;
  }
  apply();
  system.addEventListener("change", apply);
  document.addEventListener("DOMContentLoaded", () => {
    const select = document.querySelector("#appearance");
    select.value = preference;
    select.addEventListener("change", () => {
      preference = select.value;
      apply();
      try { localStorage.setItem(key, preference); } catch {}
    });
  });
})();
