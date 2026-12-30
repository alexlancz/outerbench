# outerbench 简要使用说明

在卷的最外侧连续空闲区创建测试文件并物理连续化，用无缓冲 I/O 测顺序读写速度，再按落盘位置和 RAID0 成员盘数自动判定是否合格。

## 文件

| 文件 | 说明 |
|---|---|
| `outerbench.exe` | 主程序，需管理员运行 |
| `OuterBench.cs` | C# 源码（阈值表 `ThresholdTable` 内嵌其中） |
| `README.md` | 英文完整文档 |

## 运行前提

- **管理员权限**（需要打开卷句柄与搬移簇）。
- 目标卷为 NTFS，且存在一段足够大的连续空闲区。
- 测试文件为卷根目录 `__outerbench_tmp.bin`，正常结束自动删除。

## 基本用法

```cmd
outerbench [盘符] [大小GB] [选项]
```

不带参数运行 `outerbench.exe` 等价于 `outerbench.exe E: 1`（默认盘符 `E:`、默认大小 `1` GB）。

| 选项 | 说明 |
|---|---|
| `--max-lcn N` | 只接受起始位置在卷前 N% 内的空闲区，默认 **95** |
| `--lcn HEX` | 强制指定起始 LCN（十六进制） |
| `--member-count N` | RAID0 成员盘数，用于换算速度/盘，默认 **3** |
| `--runs N` | 每项测量次数，默认 **5**（1 次预热丢弃，去最高最低后取平均） |
| `--scan` | 只查看空闲空间分布，不写盘 |
| `--keep` | 保留测试文件 |
| `--no-pause` | 结束时不等待按键（默认结束会暂停并提示按任意键关闭；stdin 被重定向时自动跳过） |

常用命令：

```cmd
:: 默认参数：等价于 E: 1（默认前 95%、3 盘 RAID0）
outerbench

:: 测 E 盘（默认前 95%、3 盘 RAID0）
outerbench E: 1

:: 4 盘 RAID0
outerbench E: 1 --member-count 4

:: 放宽到全盘搜索
outerbench E: 1 --max-lcn 100

:: 只看空闲分布
outerbench E: 1 --scan

:: 指定位置
outerbench E: 1 --lcn 1479662b
```

## 测试项目

当前默认测试 4 项（1 MB 块，无缓冲 I/O）：

- `WRITE streams qd=1`：单流顺序写（write-through）
- `WRITE contig qd=8`：单句柄 8 个在途请求、偏移连续写（write-through）
- `READ qd=1`：单请求重叠读
- `READ qd=8`：8 个在途重叠读、偏移连续

## 合格判定

1. 按落盘百分比分段：0–10%、10–20% … 90–100%。
2. `速度/盘 = 实测整卷速度 ÷ --member-count`。
3. 4 项均满足阈值 → `PASS`；任一不足 → `FAIL`。

默认单盘阈值（MB/s，与工具输出同口径）：

| 位置段 | 写 qd1 | 写连续 qd8 | 读 qd1 | 读 qd8 |
|---|---|---|---|---|
| 0–10% | 195 | 205 | 210 | 215 |
| 10–20% | 190 | 190 | 205 | 205 |
| 20–30% | 180 | 185 | 195 | 200 |
| 30–40% | 175 | 180 | 185 | 190 |
| 40–50% | 165 | 170 | 180 | 180 |
| 50–60% | 160 | 165 | 170 | 170 |
| 60–70% | 145 | 155 | 160 | 160 |
| 70–80% | 140 | 140 | 150 | 145 |
| 80–90% | 115 | 115 | 125 | 125 |
| 90–100% | 105 | 105 | 115 | 115 |

说明：
- 阈值直接写在 `OuterBench.cs` 的 `ThresholdTable` 中，不再读取外部 CSV；修改阈值需改表后重新编译。
- 阈值已含约 10% 余量，在每段最内圈边界取值。
- 80–100% 两段为外推值，命中时会标注 `extrapolated threshold`。
- 文件不连续（`physically contiguous: False`）、无落点或测量失败 → `INCONCLUSIVE`。

## 输出与退出码

每次运行的完整输出除打印到控制台外，同时写入 exe 同目录下的 `result\` 目录（自动创建），文件名格式：

```
result\<yyyyMMdd-HHmmss>_outerbench_<盘符>_<大小GB>[_sweep|_scan].txt
例：result\20261218-153012_outerbench_E_1GB.txt
```

- 文件名含日期和时间戳，同日多次运行不会覆盖；同一秒内重复启动会追加 `_2`、`_3` 后缀。
- 文件开头记录 `Started`、`Version` 与完整 `Command`，结尾记录 `Finished` 与退出码。
- 测试结束后控制台和日志中会输出总结论：`Result: Success`（退出码 0）、`Result: Fail`（1）或 `Result: Fail (INCONCLUSIVE)`（2），并显示 `Details: result\<文件名>` 提示查看详情；`--scan`/`--help`/`--version`/参数错误不输出该总结。
- 程序结束默认暂停并提示 `Press any key to close / 按任意键关闭窗口...`，可用 `--no-pause` 跳过。
- `--version` / `-v` 打印版本 tag（如 `v1.0.1`）；版本 tag 同时写入 exe 文件属性（文件版本/产品版本），可用 `outerbench.exe --version` 或右键属性查看。
- `--sweep`、`--scan` 同样落盘（带 `_sweep` / `_scan` 后缀）；`--help` 和参数错误不生成文件。

| 退出码 | 含义 |
|---|---|
| 0 | PASS（`--scan`、帮助也是 0） |
| 1 | FAIL |
| 2 | INCONCLUSIVE 或错误 |

## 注意事项

- 输出里 `at NN%` 是落盘位置，必须记录；越靠内圈（百分比越大）速度越慢。
- `extents` 大于 1 不一定不连续，只要 LCN 首尾相接即可。
- `--member-count` 必须与实际 RAID0 盘数一致，否则判定失真。
- 工具标注的 MB/s 实际按 1048576 计算，与阈值表口径一致，可直接比较。
