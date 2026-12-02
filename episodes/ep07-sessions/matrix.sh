#!/usr/bin/env bash
# 第 07 期统计：每种做法各跑 N 轮（默认 10），看追问「它还有哪些依赖？」能不能答对。
# 每条 turn 都是一个新进程，两条之间等于服务重启；只有 memory-chat 是同一个进程里连问两句。
#   bash matrix.sh 10 > matrix.txt
set -u
N=${1:-10}
cd "$(dirname "$0")"
dotnet build src -v q -nologo > /dev/null
R="dotnet run --project src --no-build --"
Q1="APP-42 现在是什么情况？"
Q2="它还有哪些依赖？"
$R reset > /dev/null
LOG=$(mktemp)
{
for i in $(seq 1 "$N"); do
  $R turn none "none-$i" "$Q2"                                   | grep '^RESULT' | sed 's/^RESULT/RESULT case=none/'
  $R chat memory "mc-$i"                                         | grep '^RESULT' | tail -1 | sed 's/^RESULT/RESULT case=memory-same-process/'
  $R turn memory "mr-$i" "$Q1" > /dev/null; $R turn memory "mr-$i" "$Q2" | grep '^RESULT' | sed 's/^RESULT/RESULT case=memory-restart/'
  $R turn client "c-$i" "$Q1"  > /dev/null; $R turn client "c-$i" "$Q2"  | grep '^RESULT' | sed 's/^RESULT/RESULT case=client-restart/'
  $R turn server "s-$i" "$Q1"  > /dev/null; $R turn server "s-$i" "$Q2"  | grep '^RESULT' | sed 's/^RESULT/RESULT case=server-restart/'
done
} | tee "$LOG"
echo
echo "== 汇总（只看追问那一轮，N=$N）"
awk '{for(i=2;i<=NF;i++){split($i,kv,"=");v[kv[1]]=kv[2]}; c=v["case"]; n[c]++; g[c" "v["grade"]]++; tok[c]=tok[c]" "v["input"]; h[c]=v["history"]; if(!(c in order)){order[c]=++k; names[k]=c}}
END{printf "%-22s %-8s %-6s %-6s %-6s %-6s %s\n","做法","答对","反问","答错","出错","历史条数","首次请求输入 Token";
for(j=1;j<=k;j++){c=names[j]; printf "%-22s %2d/%-5d %-6d %-6d %-6d %-8s%s\n",c,g[c" correct"],n[c],g[c" asked"],g[c" wrong"]+g[c" other"],g[c" error"],h[c],tok[c]}}' "$LOG"
rm -f "$LOG"
