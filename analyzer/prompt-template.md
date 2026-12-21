以下は、ショート動画（映画紹介のフリップ動画）を再生している画面を
一定間隔でキャプチャしたものです。元になった作品を特定してください。

手順はスキル（`.claude/skills/identify-movie/SKILL.md` または `.agents/skills/identify-movie/SKILL.md`）に従ってください。
守るべきことは `CLAUDE.md`（Antigravity の場合は `GEMINI.md`）に書いてあります。
**特に、顔から人物を特定しないでください。**

## フレーム

秒数は撮影開始からの経過時間で、動画の再生位置ではありません。
重複する場面は除去済みで、時間的に均等になるよう間引いてあります。

{{frames}}

## 音声の文字起こし

{{transcript}}

## テロップ・字幕の OCR

{{ocr}}

## 外部の画像検索による参考情報

{{web_detection}}

## 利用者のメモ

{{notes}}

## 出力

`{{schema}}` に従った JSON だけを返してください。
前置き・後書き・コード柵は付けないでください。

- 候補は最大 3 件、確信度の高い順
- 候補が立たない場合は `candidates` を空の配列にしてください（無理に挙げない）
- 合わない点は `mismatches` に、確認できなかった点は `unverified_points` に書いてください
- 日本語で書いてください（`title_original` と `sources` の URL を除く）
