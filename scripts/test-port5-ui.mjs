// 移植五界面回归：检查模型选择器和变更抽屉的关键行为仍由单一实现负责。
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";

const root = join(fileURLToPath(new URL("..", import.meta.url)));
const app = readFileSync(join(root, "src", "Freehand.Web", "wwwroot", "app.js"), "utf8");
const css = readFileSync(join(root, "src", "Freehand.Web", "wwwroot", "app.css"), "utf8");

const must = (text, needle, reason) => {
  if (!text.includes(needle)) throw new Error(`${reason}: 缺少 ${needle}`);
};
const mustNot = (text, needle, reason) => {
  if (text.includes(needle)) throw new Error(`${reason}: 仍包含 ${needle}`);
};

must(app, "const switcher = el(\"button\", \"picker-switch\")", "模型选择器应按连接浏览");
must(app, "const favoriteLists = () =>", "模型收藏应按连接保存");
must(app, "const refreshChangedSoon = () =>", "快速命令应合并变更刷新");
must(app, "showChanges(null, null, true, data)", "实时变更抽屉应复用概览响应");
must(app, "clearTimeout(changedTimer)", "切换会话应取消待处理刷新");
mustNot(app, "const groups = el(\"div\", \"model-groups\")", "模型选择器不应恢复多列表布局");
mustNot(app, "freehand.recentByConnection", "模型选择器不应重新排序最近使用模型");
must(css, ".pop.models .picker-switch", "模型选择器连接菜单应有独立样式");
console.log("移植五界面回归通过");
