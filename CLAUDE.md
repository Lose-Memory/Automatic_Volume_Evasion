# 工作准则

## 版本号规则（SemVer）

每次升级、发布新版本，都必须按变更类型升级版本号：

| 变更类型 | 升哪一位 | 示例 |
| --- | --- | --- |
| 修复 bug | 修订号（patch） | 1.7.1 → 1.7.2 |
| 新增功能 / 功能升级 | 次版本号（minor），修订号归零 | 1.7.2 → 1.8.0 |
| 不兼容变更 | 主版本号（major），其余归零 | 1.x.y → 2.0.0 |

发布步骤：

1. 修改 `src/AutoVolume.csproj` 的 `<Version>`
2. 在 `README.md`「更新日志」顶部加对应条目
3. 提交 `chore: 发布 vX.Y.Z`
4. `dotnet publish src/AutoVolume.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -o artifacts/publish`（先退出运行中的 AutoVolume，exe 被占用时 publish 会失败）