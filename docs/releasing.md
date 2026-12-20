# Выпуск Fukumieki для Windows

## Выпуск одной командой

Запускайте из корня репозитория в PowerShell 7. Нужны .NET 10 SDK, Git и доступ на запись в GitHub. Скрипт использует вход из настроенного Git Credential Manager. Для API GitHub также можно использовать переменную окружения `GH_TOKEN` или `GITHUB_TOKEN` текущего сеанса. Для `git push` должен работать обычный вход в Git.

```powershell
pwsh -File ./scripts/release.ps1 -Version 0.1.5 -Notes '- Кратко опишите изменения выпуска.' -WhatIf
pwsh -File ./scripts/release.ps1 -Version 0.1.5 -Notes '- Кратко опишите изменения выпуска.'
```

Для нескольких пунктов передайте `-NotesFile` с Markdown-файлом в UTF‑8. Его можно хранить вне репозитория.

```powershell
pwsh -File ./scripts/release.ps1 -Version 0.1.5 -NotesFile "$env:TEMP/fukumieki-0.1.5.md"
```

Скрипт обновит версию проекта и манифеста, запустит тесты и добавит в коммит все текущие изменения через `git add -A`, включая новые неигнорируемые файлы. Затем создаст тег, соберёт два ZIP из его исходников и отправит коммит с тегом в `origin` одной операцией. После сверки размеров и SHA‑256 обоих вложений опубликует черновик GitHub Release. Архивы останутся в `bin/releases/`.

После сбоя повторите команду с той же версией и тем же текстом. Если тег уже существует, скрипт продолжит выпуск с этого тега. Если часть ZIP уже загружена в черновик, скрипт использует исходные файлы из `bin/releases/` и сверит вложения по SHA‑256. Если GitHub оставил пустое вложение после сбоя загрузки, удалите это вложение из черновика и повторите команду.

## Выпуск вручную

Команды ниже рассчитаны на PowerShell 7.

1. Проверьте ветку и список файлов. Установите выбранную версию в свойстве `Version` и добавьте `.0` к версии Windows-манифеста. [Файл проекта](../Fukumieki.Desktop.csproj) · [Манифест](../app.manifest)

   ```powershell
   git status --short --branch
   git switch main
   git pull --ff-only origin main
   $version = '0.1.5'
   ```

2. Запустите тесты, просмотрите содержимое коммита и поставьте аннотированный тег. Выполняйте следующий шаг после успешного завершения предыдущего.

   ```powershell
   dotnet test tests/Fukumieki.Tests.csproj
   git add -A
   git -c core.whitespace=cr-at-eol diff --cached --check
   git diff --cached --stat
   git commit -m "Release Fukumieki $version"
   git tag -a $version -m "Fukumieki $version"
   ```

3. Соберите оба архива из тега. Проверьте распаковку, версию файла `fukumieki.dll` и наличие `coreclr.dll` в автономном архиве. Сохраните локальные SHA‑256.

   ```powershell
   $scratch = [IO.Directory]::CreateTempSubdirectory('fukumieki-release-').FullName
   $snapshot = Join-Path $scratch 'source.zip'
   $source = Join-Path $scratch 'source'
   git archive --format=zip "--output=$snapshot" $version
   Expand-Archive -LiteralPath $snapshot -DestinationPath $source
   & (Join-Path $source 'scripts/package-release.ps1')
   New-Item -ItemType Directory -Force bin/releases | Out-Null
   $packages = @(
       "Fukumieki-$version-win-x64.zip"
       "Fukumieki-$version-win-x64-dotnet10-required.zip"
   )
   foreach ($package in $packages) {
       Copy-Item -LiteralPath (Join-Path $source "bin/releases/$package") -Destination bin/releases
       Get-FileHash -LiteralPath "bin/releases/$package" -Algorithm SHA256
   }
   ```

4. Отправьте коммит и тег.

   ```powershell
   git push --atomic origin refs/heads/main ("refs/tags/{0}" -f $version)
   ```

5. Создайте черновик из отправленного тега, приложите оба ZIP и сверяйте SHA‑256 перед публикацией. Для команд ниже нужен GitHub CLI с выполненным `gh auth login` и Markdown-файл с изменениями по пути `$notesFile`. [Команда создания релиза](https://cli.github.com/manual/gh_release_create) · [Команда публикации черновика](https://cli.github.com/manual/gh_release_edit)

   ```powershell
   $notesFile = "$env:TEMP/fukumieki-$version.md"
   gh release create $version "bin/releases/$($packages[0])" "bin/releases/$($packages[1])" --draft --verify-tag --title "Fukumieki $version" --notes-file $notesFile
   gh api 'repos/{owner}/{repo}/releases' --jq '.[] | select(.draft) | [.tag_name, (.assets[] | [.name, .digest])]'
   ```

   Когда контрольные суммы нужного черновика совпадут с локальными, опубликуйте его.

   ```powershell
   gh release edit $version --draft=false
   ```

   Через сайт GitHub тот же черновик создаётся в **Releases → Draft a new release**. Выберите отправленный тег и прикрепите оба ZIP. [Создание релиза на GitHub](https://docs.github.com/en/repositories/releasing-projects-on-github/managing-releases-in-a-repository#creating-a-release)

Вариант `Fukumieki-<версия>-win-x64.zip` включает .NET 10. Для `Fukumieki-<версия>-win-x64-dotnet10-required.zip` нужна установленная среда выполнения .NET 10 x64. Для графика в обоих вариантах нужен WebView2 Runtime.
