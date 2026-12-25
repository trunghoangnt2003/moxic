/* Runs before first paint (loaded by index.html, kept out of inline <script> so the CSP can forbid inline scripts). */
// A visitor who chose English comes back to the /en version of the page they open.
(function () {
  try {
    var p = location.pathname;
    if (localStorage.getItem("moxic.lang") === "en" && p !== "/en" && p.indexOf("/en/") !== 0 && p.indexOf("/api/") !== 0 && p.indexOf("/assets/") !== 0)
      location.replace("/en" + (p === "/" ? "" : p) + location.search + location.hash);
  } catch (e) {}
})();
// Theme before first paint (no flash): saved choice, else dark; "system" follows the OS.
(function () {
  var p = "dark";
  try { p = localStorage.getItem("moxic.theme") || "dark"; } catch (e) {}
  var t = p === "system" ? (matchMedia("(prefers-color-scheme: light)").matches ? "light" : "dark") : p === "light" ? "light" : "dark";
  document.documentElement.dataset.theme = t;
  if (t === "light") document.querySelector('meta[name="theme-color"]').setAttribute("content", "#f5f4f0");
})();
