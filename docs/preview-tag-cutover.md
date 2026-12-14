# 预览版本号切换：`-pre.g` + 6 位提交号

新的手动预览使用 `v1.4.0-pre.g012345`。发布说明、Git tag 引用和镜像元数据仍记录或核对完整提交 SHA；短号不是安全校验，也不参与版本排序。只查询本次完整标签是否已有 Git 引用，不扫描历史提交，也不检查其他基础版本。旧的 `-release.g` + 12 位标签不改名，旧签名继续有效。正式版标签不变。

## 首次发新格式前：更新腾讯云脚本

先完成现有预览的实机测试，再切换。不要在待测试的现有预览被回收前发布新格式。以下从已合入并确认过的仓库根目录执行；确认当前没有镜像拉取任务正在处理包。预览接收脚本位置按 `/opt/filer-preview/receive` 中实际调用的路径为准，以下使用现有腾讯云部署的路径。

```bash
set -e
stamp=$(date -u +%Y%m%dT%H%M%SZ)
for path in /opt/filer-preview/preview_release.py /opt/filer-r2/{r2_machine,r2_pull,r2_notify}.py; do
  sudo cp -a "$path" "$path.bak-$stamp"
done
sudo install -o root -g root -m 0644 scripts/preview_release.py /opt/filer-preview/preview_release.py
for name in r2_machine r2_pull r2_notify; do
  sudo install -o root -g root -m 0644 "scripts/$name.py" "/opt/filer-r2/$name.py"
done
sudo systemctl restart filer-r2-notify.service
sudo systemctl is-active filer-r2-notify.service filer-r2-pull-{preview,stable}.{path,timer}
```

不改 Nginx、systemd 单元、密钥、队列、现有签名索引或序号。在离线签名机把 `scripts/sign-machine-update.py` 换为同一版本。随后按[发布清单](release-checklist.md)手动发新格式预览，再按[签名手册第 3、4 节](windows-machine-update-trust.md#3-每一版先核对发布的精确字节)验包、签名并提升，序号接着上次已用的预览序号。

## 已装旧预览的 Windows：覆盖安装一次

旧系统更新服务不识别新格式，且无感更新只替换应用槽，不替换已安装的系统服务。等首个新格式预览完成签名提升后，用经校验的安装包在默认目录覆盖安装一次，仍选“为所有用户安装”，不必卸载。打开 Filer、开启预览并检查一次更新，登记当前已签名版本。随后再用更高序号的新预览验证自动更新。未装旧预览的机器按正常首装流程即可。

若服务器脚本更新出错，先暂停新预览发布和提升，再用同一个时间戳备份恢复四个脚本并重启通知服务；不要改写签名或回拨序号。新格式已上线后，不要恢复为只认识旧格式的脚本。
