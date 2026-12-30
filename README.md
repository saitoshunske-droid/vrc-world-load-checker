# Nautilus-II VRChat Tools

VRChat制作向けのUnity Editor拡張シリーズです。すべて単体 `.cs` で、プロジェクトの `Assets/Editor` フォルダに入れるだけで使えます。
Unity 2022.3 想定。VRChat SDKへの直接依存はありません（SDK系コンポーネントは型名で判定します）。

## ツール一覧

| ツール | メニュー | 内容 |
|---|---|---|
| `VRCWorldLoadChecker.cs` | Tools > Nautilus-II > World Load Checker | ワールドの負荷集計。ポリゴン数（LOD・ShadowsOnly考慮）、ドローコール推定、テクスチャ推定メモリ、重いオブジェクトのランキング、気になる点リスト、負荷グレード目安、前回スキャンとの差分 |
| `VRCAvatarLoadChecker.cs` | Tools > Nautilus-II > Avatar Load Checker | アバターの負荷集計。ポリゴン数（合計と有効分）、PhysBone、Contact、Animator、nullボーン等の検出、目安ランク推定 |
| `VRCTextureAuditor.cs` | Tools > Nautilus-II > Texture Auditor | プロジェクト内テクスチャの監査。解像度・圧縮・Read/Write・ミップマップ・Streaming Mipmaps・Android(Quest)向け上書き等の問題候補検出 |
| `VRCSceneAuditor.cs` | Tools > Nautilus-II > Scene Auditor | シーンの整理・健全性チェック。Missing Script、空オブジェクト、命名の乱れ、階層の深さ、EditorOnly、Camera/EventSystemの重複等。検出のみでシーンは変更しません |

ランキングと問題リストは、クリックで対象オブジェクトを選択できます。絞り込み検索、レポートのコピー・ファイル保存、CSV保存に対応しています。
「気になる点」「問題候補」は確認のための目安で、意図的な設定の場合があります。

## 自動更新

各ツールのウィンドウ下部「自動更新」に、対応するマニフェストURLを一度貼ると、以後は起動時に1日1回チェックし、
新版があればSHA256照合のうえで自動適用されます（旧版は `.bak.txt` に退避され、ロールバックもできます）。

- World Load Checker: `https://raw.githubusercontent.com/saitoshunske-droid/vrc-world-load-checker/main/manifest.json`
- Avatar Load Checker: `https://raw.githubusercontent.com/saitoshunske-droid/vrc-world-load-checker/main/manifest-avatar.json`
- Texture Auditor: `https://raw.githubusercontent.com/saitoshunske-droid/vrc-world-load-checker/main/manifest-texture.json`
- Scene Auditor: `https://raw.githubusercontent.com/saitoshunske-droid/vrc-world-load-checker/main/manifest-scene.json`

by NautilusⅡ
