# VRCWorldLoadChecker

VRChatワールドの負荷をUnity Editor上で集計し、「どのオブジェクトが重いか」を特定するためのEditor拡張です。

## 使い方

1. `VRCWorldLoadChecker.cs` をプロジェクトの `Assets/Editor` フォルダに入れる
2. メニュー **Tools > Nagi > World Load Checker** を開く
3. 「シーンをスキャン」を押す

ポリゴン数（LOD考慮の推定含む）、ドローコール推定、テクスチャ推定メモリ、ライト・コライダー・Udon等の内訳、
重いオブジェクト/テクスチャ/マテリアルのランキング、気になる点リスト（Missing Script検出含む）が出ます。
ランキングと気になる点はクリックで対象オブジェクトを選択できます。

## 自動更新

ウィンドウ下部の「自動更新」に下記マニフェストURLを一度貼ると、以後は起動時に1日1回チェックし、
新版があればSHA256照合のうえで自動適用されます（旧版は `.bak.txt` に退避）。

```
https://raw.githubusercontent.com/saitoshunske-droid/vrc-world-load-checker/main/manifest.json
```

Unity 2022.3 / VRChat SDK 3 (Worlds) 想定。SDKへの直接依存はありません。
