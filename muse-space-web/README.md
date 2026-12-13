# MuseSpace 前端

Vue 3、TypeScript、Vite 和 Pinia 实现的网页创作工作台。创作者从项目进入大纲和章节，也可在工作区管理角色、世界观、文风、原著和建议。

## 运行

完整依赖、数据库和 API 配置见[本地开发快速开始](../muse-space/docs/12-部署与运维/本地开发环境.md)。后端使用 `https` 启动配置后，在本目录安装依赖并启动前端。

```bash
npm ci
npm run dev
```

开发页面为 `http://localhost:5173`。[`vite.config.ts`](vite.config.ts) 将 `/api` 和 `/hubs` 转发到 `https://localhost:7126`。生产构建使用 `npm run build`，输出到 `dist/`。

## 开发与使用

- [创作入门](../muse-space/docs/14-用户使用文档/快速开始.md)介绍网页上的首章流程。
- [前端开发规范](docs/frontend-guide.md)介绍组件、样式和 API 封装约定。
- [项目路由](src/router/modules/projects.ts)和[章节 API 封装](src/api/chapters.ts)可用于追踪页面操作。

## 网页更新提示

更新内容维护在 [`src/config/changelog.ts`](src/config/changelog.ts)。条目类型 `new`、`change`、`fix` 和 `tip` 分别用于新功能、行为变更、问题修复和使用建议。构建环境可读取 Git 历史时，Vite 将该文件最后一次修改的提交号作为提示版本。读取失败时使用 `dev`。浏览器记录已读版本，提示版本变化时再次显示。
