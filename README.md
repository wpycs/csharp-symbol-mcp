# CSharpMcp

C# 符号分析 MCP Server，基于 SCIP 索引和 Roslyn，为 AI 编码助手提供精准的代码导航能力。

## 功能

- `find_definition` — 查找符号定义位置，支持继承链溯源和 caller 上下文排序
- `find_references` — 查找符号的所有引用
- `find_implementations` — 查找接口/抽象类的实现
- `search_symbols` — 多关键词模糊搜索符号
- `get_file_outline` — Roslyn 解析文件大纲（命名空间、类、方法签名等）

## 安装

```bash
dotnet tool install --global CSharpMcp
```

## 使用

安装后直接作为 MCP Server 运行：

```bash
cssym-mcp
```

### MCP 配置示例

```json
{
  "mcpServers": {
    "csharp-symbols": {
      "command": "cssym-mcp",
      "env": {
        "CSHARP_ROOT_PATH": "C:\\your\\csharp\\project\\root",
        "SCIP_DB_PATH": "C:\\path\\to\\index.db"
      }
    }
  }
}
```

## 环境变量

| 变量 | 说明 |
|------|------|
| `CSHARP_ROOT_PATH` | C# 项目根目录，用于源文件读取和 Roslyn 解析 |
| `SCIP_DB_PATH` | SCIP 索引数据库路径（SQLite） |

## 构建

```bash
dotnet build CSharpMcp
```

## 打包

```bash
dotnet pack CSharpMcp -c Release
```

生成的 `.nupkg` 文件在 `CSharpMcp/bin/Release/` 目录下。

## License

MIT
