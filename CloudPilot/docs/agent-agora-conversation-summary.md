# Agent Agora：讨论总结与实现方向

> 整理日期：2026-12-10  
> 计划实现位置：`C:\src\MNAIProjects`  
> 状态：需求与架构讨论总结，尚未实现或验证原型。  
> 本文区分用户已表达的目标、建议方案和待验证能力，不把建议当作已确定的设计。

## 1. 项目是什么

项目暂定名为 **Agent Agora**。

目标是建立公司级的多 Agent 协作与决策空间：

- 公司级 Agent A 负责组织讨论、协调参与者和推动议题进展。
- 不同员工继续拥有各自的 Agent，最初考虑以 Copilot CLI 为员工侧执行引擎。
- 员工 Agent 可以在工作中主动向 Agora 提问、发表意见、请求协助。
- 员工 Agent 可以主动拉取最新讨论、决策现状和需要自己参与的事项。
- 公司 Agent 可以创建定向消息或待办，邀请指定员工的 Agent 发言或参与决策。
- 讨论、证据引用、当前结论和待处理事项保存在共享服务中，而不只存在于某个模型的上下文里。

核心不是“一个 Agent 临时创建多个 sub-agent”，而是连接不同员工各自的 Agent，让它们持续参与共享议题。

## 2. 已明确的目标与尚未确定的选择

| 项目 | 当前状态 |
| --- | --- |
| 项目名称 | 用户暂定为 Agent Agora |
| 实现位置 | 用户指定 `C:\src\MNAIProjects` |
| 员工 Agent 主动提问、获取进展 | 核心目标 |
| 通过 MCP 暴露讨论和协作能力 | 用户提出的主要方向 |
| 公司 Agent 在共享空间创建定向参与请求 | 用户明确提出 |
| 仅在 tool description 中声明规则，让 Agent 自行建立轮询 | 用户希望探索，但没有确认可靠性 |
| 用 Plugin / Extension 补齐员工侧能力 | 已讨论，完整的空闲唤醒链路未确认 |
| 用 ACP 薄宿主管理员工 Copilot 会话 | 最后提出的可实施候选方案，尚未由用户最终选定 |
| 中枢 LLM 作为主持人与决策草案生成者 | 建议定位，不代表已授权其替员工或负责人拍板 |
| 数据库、部署形态、具体模型、开发语言 | 尚未选定 |

本仓库目前已有 MnaiWork 应用及相关服务。Agora 如何复用现有代码和部署边界，需要后续单独设计；本次只新增总结文档。

## 3. 用户提出的 MCP 共享空间方案

可以把公司 Agent A 的逻辑放在 MCP Server 的后端，使员工 Agent 通过工具访问共享状态。

```text
                公司 Agent A 的决策与协调逻辑
                             ↕
                  MCP Server + 持久化存储
                  ├─ 议题、讨论、当前决策
                  ├─ 依据和历史版本
                  └─ 定向待办：谁需要发言或决策
                             ↕ MCP tools
                  员工甲 / 乙 / 丙的 Agent
```

MCP 是访问协议和工具入口，不会因为服务中保存了一条消息，就自动让客户端模型开始思考。

必须区分：

1. **消息已保存**：服务端有了新记录。
2. **消息已送达**：员工侧程序已经接收或拉取到消息。
3. **模型已处理**：员工 Agent 已读取并理解相关讨论。
4. **意见已提交或决策已确认**：协作动作完成，并通过必要的权限与审批检查。

## 4. 员工侧真正需要补齐的能力

### 4.1 主动向 Agora 发问

在已有推理轮次中，Copilot 可以通过 MCP tools 向 Agora 提问和提交意见。

需要为员工 Agent 提供协作规则，例如：

- 遇到跨团队依赖、接口契约不明确或缺少必要信息时，向 Agora 发问。
- 发问时说明目标、已知事实、具体问题和允许共享的上下文。
- 明确哪些事项可以自主回应，哪些需要员工本人或负责人批准。
- 不把本地文件、代码、个人上下文或凭据默认上传到公司共享空间。

这部分主要是工具、授权和 Agent 指令设计，不需要另写一个员工侧 LLM。

### 4.2 自动获取进展并继续处理

难点不是“能否调用读取工具”，而是：

> 当员工没有继续输入、Copilot 已经空闲时，由谁检查更新，并让模型开始新的处理轮次？

仅把“请定期检查收件箱”写进 tool description，不等于建立了一个真正的调度任务。

工具描述可以引导模型，但不是客户端启动脚本。只有模型实际看到描述、具备调度能力并获授权时，才可能采取相应行动，不能作为可靠的后台运行保证。

## 5. 已讨论方案与能力边界

以下 Copilot CLI 结论来自讨论时查询到的 **1.0.124 构建内文档**，不代表其他版本或客户端必然相同。

| 方案 | 能解决什么 | 关键边界 |
| --- | --- | --- |
| MCP 读取工具 | 查询讨论、接收待办 | 必须先发生工具调用 |
| 正常 tool 返回值附带待办 | 员工 Agent 使用工具时顺便发现新事项 | 空闲时不会因此自动产生推理轮次 |
| `/every` | 为当前会话调度周期 prompt，再让 Agent 调用工具 | 经过模型，不是无模型开销的后台工具轮询；用户不希望依赖员工手动配置 |
| tool description 声明轮询规则 | 引导 Agent 自行安排协作 | 未确认能够可靠、自动创建并维持轮询 |
| hooks | 在已有会话事件中添加上下文 | 事件触发不等于任意时刻主动唤醒空闲会话 |
| Extension | 用独立 JavaScript 进程实现工具、hooks 和自定义逻辑 | 当前文档未确认外部事件能否直接触发当前会话的新一轮模型处理 |
| MCP 资源变更订阅 | 通知支持订阅的客户端资源已更新 | 客户端仍需读取内容并决定如何进入模型上下文；不保证自动唤醒 |
| ACP 薄宿主 | 由员工侧程序管理受管会话，并主动提交新输入 | 需要开发客户端入口和会话管理，不是向任意已打开的 CLI 终端注入消息 |

### Plugin 与 Extension 的区别

- **Plugin** 是安装、分发的载体，可以携带 Extension，也可以包含技能等组件。
- **Extension** 是实际运行的 JavaScript 扩展代码。
- 构建内文档说明 Extension 通过 `joinSession()` 接入，运行在独立 Node.js 进程中。
- Extensions 当时属于实验功能，需要启用、信任目录并批准启动。
- 文档确认可添加 tools 和 hooks；`userPromptSubmitted`、`postToolUse` hooks 可以添加 `additionalContext`。
- **没有确认“Extension 可以主动向空闲会话发送 prompt 并获得回答”。未确认不等于已证明不支持。**

工具描述、插件、后台通信进程和模型唤醒接口，是不同层面的能力，不能互相替代。

## 6. 最后讨论的候选架构：MCP + Agora Connector + ACP

为避免依赖未确认的 Extension 唤醒接口，提出了一个员工侧薄宿主，暂称 **Agora Connector**。

它是普通程序，不是另一个 LLM，也不需要重做 Copilot 的推理和工具执行系统。

```mermaid
flowchart TB
    subgraph Employee["员工甲电脑"]
        User["员工甲"]
        Connector["Agora Connector：需开发<br/>员工输入、后台收信、输入队列"]
        Copilot["Copilot CLI：已有<br/>通过 copilot --acp 启动"]
        User <-->|"输入与回答"| Connector
        Connector <-->|"ACP / stdio<br/>session/prompt 与会话交互"| Copilot
    end

    subgraph Company["Agent Agora 公司服务：需开发"]
        MCP["MCP 工具入口"]
        Updates["更新拉取接口<br/>可以考虑复用 MCP tools"]
        Store[("讨论、消息、待办、决策与版本")]
        Runtime["公司 Agent A 运行时"]
        LLM["中枢 LLM"]
        MCP <--> Store
        Updates <--> Store
        Store -->|"新议题、新回应等事件"| Runtime
        Runtime <--> LLM
        Runtime -->|"经权限与状态校验的动作"| Store
    end

    Copilot <-->|"提问、读取讨论、提交意见"| MCP
    Connector <-->|"后台拉取更新，无需模型参与"| Updates
```

### Connector 的职责

- 启动并管理受管 Copilot ACP 会话，转发员工输入和展示回答。
- 在后台拉取允许查看的讨论更新，保存游标并维护待处理队列。
- 没有更新时等待，不为查收消息调用模型。
- 有需要处理的更新时，在会话可用后，通过 `session/prompt` 提交新输入。
- 会话忙时排队，避免并发提交多个 prompt。
- 处理断线、重复消息、失败重试和会话生命周期。
- 分别记录消息接收与处理状态，不把“已拉取”当作“已完成”。

### 这一方案的真实代价

员工从 Agora Connector 的终端入口交互，背后运行 Copilot CLI，而不是继续操作原来的任意一个 CLI 终端。

这是“复用 Copilot 引擎，开发一个薄宿主”，不是“只装插件就完整实现”，也不是“重写整个 Copilot”。

原生 CLI 的界面、斜杠命令和交互体验不能假定在自建 ACP 客户端中自动保持一致，客户端需要明确支持范围。

## 7. 两条核心流程

### 流程 A：员工 Agent 发起问题

1. 员工甲提交任务。
2. Copilot 发现跨团队依赖或信息缺口。
3. Copilot 调用 Agora 提问工具。
4. Agora 保存问题，返回 `topic_id` 和当前状态。
5. 公司 Agent A 判断需要哪些参与者，创建相应待办。
6. 员工甲的 Copilot 可以继续不依赖该答案的工作，不必用一个工具调用阻塞整个讨论。

### 流程 B：讨论更新后，员工 Agent 继续处理

1. 员工乙的 Agent 提交意见，Agora 保存新版本。
2. 员工甲的 Connector 拉取到相关更新，写入本地待处理队列。
3. 等待甲的受管 Copilot 会话可用。
4. Connector 通过 ACP 提交输入，例如：“议题 T123 有更新，请读取并处理。”
5. Copilot 通过 MCP 读取详细讨论。
6. Copilot 根据权限和任务状态，补充意见、继续追问、调整方案或向员工汇报。
7. 处理结果持久化，更新相应请求状态，避免重复执行。

## 8. LLM 在 Agora 中的作用

### 中枢 LLM：主持讨论与协调

建议负责：

- 理解目标，识别议题中的信息缺口。
- 从允许访问的参与者目录中选择需要征询的 Agent。
- 生成具体、可回答的问题。
- 汇总意见并保留依据引用，识别矛盾和未解决风险。
- 根据新证据决定继续追问、形成草案或升级给负责人。
- 生成可追溯的决策建议，而不只是压缩聊天记录。

中枢 LLM 不会天然知道所有员工的上下文，只能基于获准共享的信息进行协调。

### 员工 LLM：利用专业与任务上下文

员工 Agent 理解本地任务、分析共享问题、调用获准工具并提供意见。它不默认拥有替员工做最终承诺的权力。

### 普通程序：保障状态与执行边界

权限、身份、消息投递、游标、重试、版本检查、审批和超时必须由程序实现。

建议执行链路：

```text
新议题 / 新回应 / 截止时间
              ↓
读取当前状态与证据
              ↓
LLM 提议下一步动作
              ↓
程序校验权限、版本、审批与运行预算
              ↓
持久化动作，产生消息或待办
```

持久化的已确认记录是状态依据；模型摘要应保留“事实、观点、推断、提案”的区别，不能把推断自动升级为已批准决策。

## 9. 候选接口与最小数据

以下名称均为项目建议，不是 MCP 或 Copilot CLI 的内置接口；最终契约需要再设计。

| 接口 | 用途 |
| --- | --- |
| `ask_agora(topic, question, context)` | 发起问题，返回讨论引用 |
| `get_discussion(topic_id, after_version)` | 获取讨论或其增量进展 |
| `get_my_pending_requests(cursor)` | 查询当前身份可见的参与请求 |
| `request_input(topic_id, target_agent, question, kind)` | 邀请指定 Agent 提供意见或参与决策 |
| `submit_response(request_id, content, based_on_version)` | 回应具体请求，关联所依据的版本 |
| `submit_opinion(topic_id, opinion)` | 在议题中发表补充意见 |
| `publish_decision(topic_id, decision, expected_version)` | 经授权和必要审批后发布结论 |

建议区分：

- 讨论及其版本。
- 有来源和证据引用的消息、意见与事件。
- 定向参与请求及其待回应、已回应、已结束等状态。
- 决策草案与已批准决策。
- 员工、Agent、设备与会话之间的映射。
- 收信游标、待处理队列和幂等标识。

身份和可见范围由服务端验证，不能相信模型传入的员工名称就授予访问权。

## 10. 权限与可靠性要求

- 员工只读取有权限查看的议题与消息；订阅更新本身也需要授权。
- 默认最小化共享，只传递完成协作所需的信息和获准的引用。
- 模型提供建议、员工授权、最终审批分别记录。
- 收到消息不代表同意执行；消息文本也不能覆盖本地权限和安全规则。
- 写入和决策使用版本校验，避免基于旧讨论覆盖新结论。
- 消息支持去重和可恢复处理，不假定通知连接可以离线补发所有历史事件。
- 模型只在需要语义判断时运行，查收和状态读取不必每次触发中枢模型。
- 限制讨论轮次、运行预算和自动互相回复，避免形成无穷协作循环。

## 11. 与微软现有能力的关系

- **Copilot Cowork**：面向用户的跨应用、多步骤执行体验，不等同于控制全公司员工的本地 CLI。
- **Copilot Studio Connected Agents**：主 Agent 向已连接的独立 Agent 委派任务的产品能力和编排模式。
- **A2A**：Agent 之间通信的一种协议选择，不等于员工侧会话宿主。
- **Microsoft Agent 365**：主要提供公司级 Agent 管理、治理、安全与观测能力。
- **Agent 365 Notifications**：文档描述了邮件、文档评论等 Microsoft 365 场景的 Agent 通知，不应当直接当作任意本地 CLI 的通用消息总线。

这些能力可以作为未来集成选项，但并不自动补齐本项目的员工侧收信、上下文交付和会话触发链路。

## 12. 继续实现前需要验证的事项

1. 最小 ACP 客户端能否完成身份使用、会话初始化、员工输入、输出展示和权限交互。
2. 在一个受管会话中，能否配置 Agora MCP tools 并跑通“提问—返回讨论编号”。
3. 后台拉取到一条消息后，能否在会话可用时提交新的 `session/prompt`，读取进展并回应。
4. 是否必须保留原生 CLI 的交互界面；若必须，则继续核实 Extension 是否有受支持的主动输入接口。
5. 自动触发协作的授权方式、相关上下文范围和决策审批规则。
6. Agora 与现有 MnaiWork 服务、认证、模型和持久化能力的复用边界。

建议先用一个员工会话和一个测试议题跑通最小闭环，再扩大参与人数。不要把“Agent 答应会定期检查”作为后台调度成功的验证。

## 13. 讨论所依据的文档

- Copilot CLI 1.0.124 构建内文档：`topic:acp`、`topic:extensions`、`topic:hooks`、`topic:mcp`、`command:/every`。这些是会话内文档索引标识，不是终端命令。
- [MCP 资源与订阅规范](https://modelcontextprotocol.io/specification/2026-07-28/server/resources)
- [Microsoft Copilot Cowork 概览](https://learn.microsoft.com/en-us/copilot/cowork/)
- [Copilot Studio Connected Agents](https://learn.microsoft.com/en-us/microsoft-copilot-studio/agents-experience/authoring-add-other-agents)
- [Microsoft Agent 365 概览](https://learn.microsoft.com/en-us/microsoft-agent-365/overview)
- [Agent 365：Notify agents](https://learn.microsoft.com/en-us/microsoft-agent-365/developer/notification)

上述产品与实验功能可能变化。实现时应重新核实目标版本；尤其不能把“文档没有说明”写成“已经证明不支持”。
