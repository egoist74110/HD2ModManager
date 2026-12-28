"""把 docs/guide 的分页教程合成单文件版（样式、脚本、图片全部内嵌）。

改完分页教程、样式、脚本或图片后运行：python tools/BuildGuide.py
只用标准库；中文和英文各输出一份。
"""
import base64
import re
from pathlib import Path

GUIDE = Path(__file__).resolve().parent.parent / "docs" / "guide"
PAGES = ["index", "install-mod", "body-mapping", "l4d2-import", "ias"]
OUTPUTS = {
    GUIDE: ("HD2ModManager-使用教程.html", "HD2ModManager 使用教程（单文件离线版）"),
    GUIDE / "en": ("HD2ModManager-tutorial.html", "HD2ModManager tutorials (single-file offline version)"),
}

TAB_SCRIPT = """
(function () {
  'use strict';
  function setTab(tabId, scrollId) {
    var panels = document.querySelectorAll('.tab-panel');
    for (var i = 0; i < panels.length; i++) {
      panels[i].hidden = panels[i].getAttribute('data-tab') !== tabId;
    }
    var pills = document.querySelectorAll('.topbar-nav .nav-pill[data-tab-target]');
    for (var j = 0; j < pills.length; j++) {
      pills[j].classList.toggle('is-current', pills[j].getAttribute('data-tab-target') === tabId);
    }
    if (scrollId) {
      var panel = document.querySelector('.tab-panel[data-tab="' + tabId + '"]');
      var target = panel ? panel.querySelector('#' + scrollId) : null;
      if (target) {
        target.scrollIntoView({ behavior: 'smooth', block: 'start' });
        return;
      }
    }
    window.scrollTo({ top: 0, behavior: 'auto' });
  }

  document.addEventListener('click', function (e) {
    var link = e.target.closest('a[data-tab-target]');
    if (!link) return;
    e.preventDefault();
    setTab(link.getAttribute('data-tab-target'), link.getAttribute('data-scroll-target'));
  });
})();
"""


def read(path):
    return path.read_text(encoding="utf-8")


def between(text, start, end):
    begin = text.index(start) + len(start)
    return text[begin:text.index(end, begin)]


def link(match):
    page, anchor = match[1], match[2]
    if page not in PAGES:
        raise SystemExit(f"教程里有指向未知页面的链接：{page}.html")
    scroll = f' data-scroll-target="{anchor}"' if anchor else ""
    return f'href="#tab-{page}" data-tab-target="{page}"{scroll}'


def build(folder, name, title):
    def image(match):
        data = base64.b64encode((folder / match[1]).read_bytes()).decode("ascii")
        return f'data-src="data:image/png;base64,{data}"'

    def inline(html):
        html = re.sub(r'href="([\w-]+)\.html(?:#([\w-]+))?"', link, html)
        return re.sub(r'data-src="(img/[^"]+\.png)"', image, html)

    index = read(folder / "index.html")
    lang = re.search(r'<html lang="([^"]+)"', index)[1]
    # 单文件版会被单独下载，另一种语言的相对链接在那里打不开，去掉。
    header = re.sub(r'\s*<a class="nav-pill"[^>]*hreflang=[^>]*>.*?</a>', "", between(index, "<body>", "<main"))
    panels = "".join(
        f'    <div class="tab-panel" data-tab="{page}"{"" if page == "index" else " hidden"}>\n'
        + inline(between(read(folder / f"{page}.html"), '<main class="container">', "</main>")).rstrip()
        + "\n    </div>\n"
        for page in PAGES)
    html = f"""<!DOCTYPE html>
<html lang="{lang}">
<head>
  <meta charset="UTF-8">
  <meta name="viewport" content="width=device-width, initial-scale=1.0">
  <title>{title}</title>
  <style>
{read(GUIDE / "assets" / "guide.css")}
  </style>
</head>
<body>{inline(header)}<main class="container">
{panels}  </main>

  <script>
{read(GUIDE / "assets" / "guide.js")}
  </script>
  <script>
{TAB_SCRIPT}
  </script>
</body>
</html>
"""
    (folder / name).write_text(html, encoding="utf-8", newline="\n")
    print(folder / name, f"{len(html) // 1024} KB")


if __name__ == "__main__":
    for folder, (name, title) in OUTPUTS.items():
        build(folder, name, title)
