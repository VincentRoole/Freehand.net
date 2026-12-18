/* 开场动画：在页面自身的背景（浅色或深色）上，标志像影片中那样被写出来，
   一笔从尾部写到横杠末端，名字在其旁边被擦入显现，随后整个 logo
   飞向侧边栏的 logo 并变成它。每个窗口只播一次：同一标签页中刷新会直接进入应用。
   点击或按键可将其缩短。 */
(function splash() {
  "use strict";
  const KEY = "freehand.splashed";
  try {
    if (sessionStorage.getItem(KEY)) return;
    sessionStorage.setItem(KEY, "1");
  } catch { /* 存储被拒绝：显示出来 */ }
  // 在自动化环境下或开启了减少动态效果时，没人愿意看完它
  if (navigator.webdriver || matchMedia("(prefers-reduced-motion: reduce)").matches) return;

  const root = document.documentElement;
  const overlay = document.createElement("div");
  overlay.id = "splash";
  overlay.setAttribute("aria-hidden", "true");
  document.body.prepend(overlay);
  root.classList.add("splashing");

  let done = false;
  function finish() {
    if (done) return;
    done = true;
    overlay.remove();
    root.classList.remove("splashing");
  }
  setTimeout(finish, 9000);  // 无论出什么错，应用都绝不会被留在白屏之后

  const seg = (t, a, b) => Math.min(1, Math.max(0, (t - a) / (b - a)));
  const io3 = (k) => (k < .5 ? 4 * k * k * k : 1 - Math.pow(-2 * k + 2, 3) / 2);
  const out3 = (k) => 1 - Math.pow(1 - k, 3);
  const lerp = (a, b, k) => a + (b - a) * k;

  // 毫秒数，对应影片的 28.0 到 31.0 s 之后，然后飞向侧边栏
  const T = { draw: [100, 1600], shift: [1300, 2600], word: [1700, 3000], move: [3300, 4150] };

  fetch("/splash.svg").then((r) => (r.ok ? r.text() : Promise.reject(new Error(r.status)))).then((src) => {
    overlay.innerHTML = src;
    const svg = overlay.querySelector("svg"), mark = svg.querySelector(".mark"), word = svg.querySelector(".word");
    const markPaths = [...mark.querySelectorAll("path")], wordPath = word.querySelector("path");
    const MARK_D = markPaths[0].getAttribute("d");
    // 名字由左侧被一个柔和边缘逐渐揭示，如同影片中那样
    const defs = svg.querySelector("defs");
    defs.insertAdjacentHTML("beforeend",
      '<linearGradient id="fh-splash-wipe" gradientUnits="userSpaceOnUse" y1="0" y2="0">' +
      '<stop offset="0" stop-color="#fff"/><stop offset="1" stop-color="#fff" stop-opacity="0"/></linearGradient>' +
      '<mask id="fh-splash-mask" maskUnits="userSpaceOnUse" x="150" y="-60" width="820" height="380">' +
      '<rect x="150" y="-60" width="820" height="380" fill="url(#fh-splash-wipe)"/></mask>');
    const wipe = defs.querySelector("#fh-splash-wipe");
    word.setAttribute("mask", "url(#fh-splash-mask)");

    const PEN = window.freehandPen(markPaths[0]);  // pen.js：标志沿其唯一的一笔逐渐长出
    let penK = -1;
    function drawMark(k) {
      if (k === penK) return;
      penK = k;
      const d = k < 1 ? PEN.at(k) : MARK_D;
      for (const p of markPaths) p.setAttribute("d", d);
    }

    // 书写时标志独自居中且较大；随后它为名字让出位置。
    const box = mark.getBBox(), cx = box.x + box.width / 2, cy = box.y + box.height / 2;
    const vb = svg.viewBox.baseVal, DX = vb.x + vb.width / 2 - cx, DY = 23.8, GROW = 1.34;
    /* 页面所在主题的标志墨迹中的名字，侧边栏的标志用的也是同一个，每一帧都会检查：
       动画开始后主题才放到页面上（一个起初没有主题的页面）是可能的，
       而背景作为主题的一个变量，会随之立即改变。 */
    const DARK = matchMedia("(prefers-color-scheme: dark)");
    let painted = "";
    function ink() {
      const theme = root.dataset.theme, dark = theme === "dark" || (theme !== "light" && DARK.matches);
      const c = dark ? "rgb(245,245,242)" : "rgb(11,11,12)";
      if (c === painted) return;
      painted = c;
      wordPath.setAttribute("fill", c);
      wordPath.setAttribute("stroke", c);
    }
    let flight = null;  // 侧边栏标志的位置，在飞行开始时测量一次

    function flightPlan() {
      const side = document.getElementById("side");
      const img = [...document.querySelectorAll("#side .logo img")].find((el) => el.offsetWidth > 0);
      const from = svg.getBoundingClientRect();
      if (!img || !side || side.getAttribute("aria-hidden") === "true") return { from, to: null };
      const to = img.getBoundingClientRect();
      const seen = to.width > 0 && to.right > 0 && to.left < innerWidth && to.bottom > 0 && to.top < innerHeight;
      return { from, to: seen ? to : null };
    }

    let start = performance.now();
    function frame(now) {
      if (done) return;
      const t = now - start;
      ink();
      drawMark(io3(seg(t, ...T.draw)));
      const sh = 1 - io3(seg(t, ...T.shift));
      mark.setAttribute("transform", `translate(${(DX * sh).toFixed(2)} ${(DY * sh).toFixed(2)}) ` +
        `translate(${cx} ${cy}) scale(${lerp(1, GROW, sh).toFixed(4)}) translate(${-cx} ${-cy})`);
      const kw = out3(seg(t, ...T.word));
      word.style.opacity = seg(t, T.word[0], T.word[0] + 400).toFixed(3);
      word.setAttribute("transform", `translate(${((1 - kw) * -23).toFixed(2)} 0)`);
      const edge = lerp(205, 935, kw);  // 从名字稍前一直到越过其结尾，柔和边缘宽 32 个单位
      wipe.setAttribute("x1", (edge - 32).toFixed(1));
      wipe.setAttribute("x2", edge.toFixed(1));

      if (t >= T.move[0]) {
        if (!flight) {
          flight = flightPlan();
          overlay.style.pointerEvents = "none";  // 标志一离开，应用就作出响应
        }
        const k = io3(seg(t, ...T.move)), { from, to } = flight;
        if (to) {
          const s = lerp(1, to.width / from.width, k);
          svg.style.transform = `translate(${lerp(0, to.left - from.left, k).toFixed(2)}px,` +
            `${lerp(0, to.top - from.top, k).toFixed(2)}px) scale(${s.toFixed(5)})`;
        } else {
          svg.style.opacity = (1 - k).toFixed(3);
          svg.style.transform = `scale(${lerp(1, .94, k).toFixed(4)})`;
        }
        const veil = (1 - out3(seg(t, T.move[0] + 50, T.move[1]))) * 100;
        overlay.style.backgroundColor = `color-mix(in srgb, var(--bg) ${veil.toFixed(1)}%, transparent)`;
        if (t >= T.move[1]) { finish(); return; }
      }
      requestAnimationFrame(frame);
    }
    // 点击或按键可跳到飞行阶段，标志为完整状态
    const skip = () => {
      const t = performance.now() - start;
      if (t < T.move[0]) start = performance.now() - T.move[0];
    };
    overlay.addEventListener("pointerdown", skip);
    addEventListener("keydown", skip, { once: true });
    start = performance.now();
    frame(start);  // 刚解析完成的标记一次都不允许被绘制
  }).catch(finish);
})();
