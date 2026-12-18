/* 新会话的欢迎页随应用打开而出现：标志作为开场动画被绘制出来（图形
   以一笔画成，更大且独立，随后为名字让位，名字从左侧擦入），接着是
   其下方的文字，以同样的方式擦入。
   页面自身的图像保持原位，仅在其上方的绘制动画移动时被隐藏；动画结束后
   会被移除，因此最终留下的正是静态页面本身。 */
(function welcomeMotion() {
  "use strict";
  const root = document.documentElement;
  const texts = new Map();
  const load = (url) => {
    if (!texts.has(url)) {
      texts.set(url, fetch(url).then((r) => (r.ok ? r.text() : Promise.reject(new Error(r.status)))));
      texts.get(url).catch(() => texts.delete(url));
    }
    return texts.get(url);
  };
  const seg = (t, a, b) => Math.min(1, Math.max(0, (t - a) / (b - a)));
  const io3 = (k) => (k < .5 ? 4 * k * k * k : 1 - Math.pow(-2 * k + 2, 3) / 2);
  const out3 = (k) => 1 - Math.pow(1 - k, 3);
  const lerp = (a, b, k) => a + (b - a) * k;
  // 毫秒：开场动画的编排，稍快一些，随后是文字
  const T = { draw: [80, 1300], shift: [1050, 2150], still: [1300, 1900], word: [1400, 2500], line: [2150, 3250] };
  let made = 0;
  /* 正在播放的动画于何时开始。播放期间页面会被重新绘制（选择某个项目会立即绘制一次，
     并在项目加载完成后再绘制一次以显示其名称）：新页面从旧页面的进度处继续，
     而不是变白后从头开始。 */
  let playing = null;

  function overlay(src, holder) {
    const box = document.createElement("div");
    // 渐变和遮罩的 id 属于页面而非文件：两幅绘制动画不得共用它们
    const tag = "fh-w" + (++made) + "-";
    box.innerHTML = src.replace(/fh-splash-/g, tag).replace(/id="sg"/g, `id="${tag}sg"`)
      .replace(/url\(#sg\)/g, `url(#${tag}sg)`);
    const svg = box.querySelector("svg");
    svg.removeAttribute("role");
    svg.setAttribute("aria-hidden", "true");
    svg.setAttribute("class", "welcome-motion");
    holder.append(svg);
    return { svg, tag };
  }

  // 从左侧展开的柔和边缘逐渐显现 *node*：即开场动画对名字的处理方式。
  function wiper(svg, tag, node, x, width, from, to) {
    const defs = svg.querySelector("defs") || svg.insertBefore(document.createElementNS(svg.namespaceURI, "defs"),
      svg.firstChild);
    const y = svg.viewBox.baseVal.y - 60, height = svg.viewBox.baseVal.height + 120;
    defs.insertAdjacentHTML("beforeend",
      `<linearGradient id="${tag}wipe" gradientUnits="userSpaceOnUse" y1="0" y2="0">` +
      '<stop offset="0" stop-color="#fff"/><stop offset="1" stop-color="#fff" stop-opacity="0"/></linearGradient>' +
      `<mask id="${tag}mask" maskUnits="userSpaceOnUse" x="${x}" y="${y}" width="${width}" height="${height}">` +
      `<rect x="${x}" y="${y}" width="${width}" height="${height}" fill="url(#${tag}wipe)"/></mask>`);
    const wipe = svg.querySelector(`#${tag}wipe`);
    node.setAttribute("mask", `url(#${tag}mask)`);
    // *k* 从 0 到 1：边缘从 *from* 移动到 *to*；*soft* 是其宽度，*slide* 表示节点来自多远的距离
    return (k, fade, soft, slide) => {
      node.style.opacity = fade.toFixed(3);
      node.setAttribute("transform", `translate(${((1 - k) * -slide).toFixed(2)} 0)`);
      const edge = lerp(from, to, k);
      wipe.setAttribute("x1", (edge - soft).toFixed(1));
      wipe.setAttribute("x2", edge.toFixed(1));
    };
  }

  /* 该标志的绘制方式与开场动画书写它的方式完全一致：影片轮廓沿着笔触逐渐生长。
     该轮廓比 Logo 自身的标志更细，并且完全位于其内部；在 Logo 向旁边移动时，
     Logo 的标志会覆盖在其上方，因此绘制结束时即为页面上所呈现的图像，
     当图像正式就位时不会发生任何变化。 */
  function logo(svg, tag, logoMark) {
    const mark = svg.querySelector(".mark"), word = svg.querySelector(".word");
    const markPaths = [...mark.querySelectorAll("path")], wordPath = word.querySelector("path");
    const pen = window.freehandPen(markPaths[0]);
    const still = mark.cloneNode(true);
    for (const p of still.querySelectorAll("path")) p.setAttribute("d", logoMark);
    still.setAttribute("class", "mark-still");
    still.style.opacity = "0";
    mark.after(still);
    const name = wiper(svg, tag, word, 150, 820, 205, 935);  // 开场动画自身的参数
    const b = mark.getBBox(), cx = b.x + b.width / 2, cy = b.y + b.height / 2;
    const vb = svg.viewBox.baseVal, DX = vb.x + vb.width / 2 - cx, DY = 23.8, GROW = 1.34;
    const dark = matchMedia("(prefers-color-scheme: dark)");
    let penK = -1;
    return (t) => {
      const theme = root.dataset.theme, ink = theme === "dark" || (theme !== "light" && dark.matches)
        ? "rgb(245,245,242)" : "rgb(11,11,12)";
      wordPath.setAttribute("fill", ink);
      wordPath.setAttribute("stroke", ink);
      const k = io3(seg(t, ...T.draw));
      if (k !== penK) {
        penK = k;
        const d = pen.at(k);
        for (const p of markPaths) p.setAttribute("d", d);
      }
      still.style.opacity = io3(seg(t, ...T.still)).toFixed(3);
      const sh = 1 - io3(seg(t, ...T.shift));
      const move = `translate(${(DX * sh).toFixed(2)} ${(DY * sh).toFixed(2)}) ` +
        `translate(${cx} ${cy}) scale(${lerp(1, GROW, sh).toFixed(4)}) translate(${-cx} ${-cy})`;
      mark.setAttribute("transform", move);
      still.setAttribute("transform", move);
      name(out3(seg(t, ...T.word)), seg(t, T.word[0], T.word[0] + 350), 32, 23);
    };
  }

  // 文字随名称一同出现，其柔和边缘和滑动幅度与其尺寸成比例。
  function lettering(svg, tag) {
    const shape = svg.querySelector("path"), vb = svg.viewBox.baseVal, scale = vb.width / 904.75;
    const soft = 32 * scale * 1.6, line = wiper(svg, tag, shape, vb.x - 20, vb.width + soft + 40, vb.x,
      vb.x + vb.width + soft);
    return (t) => line(out3(seg(t, ...T.line)), seg(t, T.line[0], T.line[0] + 350), soft, 23 * scale);
  }

  // 返回是否播放：在自动化或减弱动画模式下绝不播放，也不会在开场动画期间播放，开场动画
  // 刚刚已经绘制过 logo 本身。
  window.freehandWelcomeMotion = function freehandWelcomeMotion(box) {
    if (navigator.webdriver || matchMedia("(prefers-reduced-motion: reduce)").matches
      || root.classList.contains("splashing") || !window.freehandPen) return false;
    const brand = box.querySelector(".welcome-brand"), tagline = box.querySelector(".welcome-tagline");
    if (!brand) return false;
    const holders = [brand, tagline].filter(Boolean);
    for (const h of holders) h.classList.add("writing");
    let over = false;
    const settle = () => {
      if (over) return;
      over = true;
      for (const h of holders) {
        h.classList.remove("writing");
        h.querySelector(":scope > .welcome-motion")?.remove();
      }
    };
    const end = tagline ? T.line[1] : Math.max(T.word[1], T.still[1]);
    setTimeout(settle, end + 4000);  // 无论出什么问题，页面都不会失去它的 logo
    Promise.all([load("/splash.svg"), load("/logo-on-light.svg"), tagline ? load("/welcome-tagline.svg") : null])
      .then(([logoSrc, stillSrc, lineSrc]) => {
        if (over || !box.isConnected) return settle();
        const logoMark = stillSrc.match(/<path[^>]* d="([^"]+)"/)[1];  // logo 的第一个路径是它的标志图形
        const a = overlay(logoSrc, brand), steps = [logo(a.svg, a.tag, logoMark)];
        if (lineSrc) {
          const b = overlay(lineSrc, tagline);
          steps.push(lettering(b.svg, b.tag));
        }
        const now = performance.now();
        const start = playing !== null && now - playing < end ? playing : now;
        playing = start;
        const frame = (now) => {
          if (over) return;
          if (!box.isConnected) return settle();
          const t = now - start;
          for (const step of steps) step(t);
          if (t >= end) return settle();
          requestAnimationFrame(frame);
        };
        frame(now);  // 刚解析完成的绘图一次也不能被绘制出来
      }).catch(settle);
    return true;
  };
})();
