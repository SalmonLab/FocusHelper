# Word 連携の実装方針

- .NET 8 の Windows Forms 常駐プロセスを使用する。通知領域で状態と終了操作を提供し、初期ショートカットは Ctrl+Alt+F とする。
- 前面 Word ウィンドウの文書ペインから Native Object Model を取得する。Window.RangeFromPoint と Word の文境界を使い、編集用 Selection から独立した Range を保持する。
- 低レベル入力フックは前面 Word の文書ペイン内の左クリックと、文を表示中の修飾キーなしの上下矢印を受け取る。文書ペイン内でも文が見つからないクリックでは対象文を変えない。文の判定、範囲計算、スクロールはフックから戻った後に行う。対象外の入力はそのまま渡す。
- Window.GetPoint で文を表示行ごとの矩形に変換する。操作を受け取らずフォーカスも取らない暗幕で、文書表示領域から矩形を除いた部分を暗くする。
- Window.ScrollIntoView で必要に応じて対象を表示し、SmallScroll と座標の再計測で縦中央へ近づける。文書端やスクロール刻みで止まる場合は最も近い位置を採用する。
- 前面ウィンドウの変更、スクロールやリサイズに応じて暗幕を更新する。文書ペインを確認できない間は暗幕を隠す。
- 主要な確認は、改行・折り返し、同じ行に複数文、連続移動、中央寄せ、文書端、Word の選択維持、オフ後の通常入力とする。

[RangeFromPoint](https://learn.microsoft.com/en-us/office/vba/api/word.window.rangefrompoint) · [GetPoint](https://learn.microsoft.com/en-us/office/vba/api/word.window.getpoint) · [ScrollIntoView](https://learn.microsoft.com/en-us/office/vba/api/word.window.scrollintoview) · [SmallScroll](https://learn.microsoft.com/en-us/office/vba/api/word.window.smallscroll)

## ビルドと起動

- 開発には .NET 8 SDK、実行には .NET 8 Desktop Runtime とデスクトップ版 Word を使用する。通常のユーザー権限で実行する。
- `dotnet publish -c Release --no-self-contained` を実行し、`bin/Release/net8.0-windows/publish/FocusHelper.exe` を起動する。別の場所へ移す場合は publish フォルダー一式を移す。
- Word を前面にして Ctrl+Alt+F を押すと、文書表示領域が暗くなる。本文をクリックして文を選ぶ。Esc または Ctrl+Alt+F でオフにし、通知領域メニューの「終了」で常駐を終了する。

## Windows 実機での確認

デスクトップ版 Word の印刷レイアウトに新規文書を作り、画面座標のマウス入力とキー入力で Release 配布物を確認した。

| 観点 | 実測結果 |
|---|---|
| 折り返しと同じ行の前文 | 日本語の3行文で、文頭・文末の背景の赤成分は255、同じ行の前文の背景は255から108に変化。英語の折り返し文でも確認。 |
| マウス操作 | ポインター移動のみでは対象文を維持。暗く表示されている前文をクリックすると暗幕の範囲が切り替わった。 |
| 矢印移動と中央寄せ | 下矢印で次の文、上矢印で元の3行文へ移動。表示領域の縦中央との誤差はそれぞれ7 px、7 px。 |
| Word の編集状態 | 選択範囲 `0–5` と挿入位置 `0–0` の両方で、クリック・上下移動の前後に位置を維持。 |
| 文書端とオフ | 先頭で上、末尾で下を押しても対象を維持。オフ後はクリックで Word の挿入位置が変わった。 |
| 配布物の起動 | クリーンビルド後に配布物で確認。空白と日本語を含むフォルダーからも起動を確認。 |
| 常駐時の負荷 | 短時間の試行で作業セットは起動後46.6 MiB、Word 読書操作時68.2 MiB。アイドル1.5秒と一連の操作でプロセス CPU 時間の増分は計測上0秒。 |

確認範囲は単一モニターのテスト環境と Word の印刷レイアウト。複数モニター間の DPI 切り替え、分割ペイン、縦書き、特殊な本文レイアウトは未検証。

## Chrome のページ本体

- 常駐アプリは Chrome の前面ウィンドウから UI Automation の Document と TextPattern を取得する。Word と同じ入力フックと暗幕を使用する。
- UI Automation の全文から句読点と改行で文を区切る。RangeFromPoint でクリックされた位置を調べ、FindText の結果が文からずれる場合は、近くの範囲を実際の文と照合する。描画する矩形は表示領域に収め、同じ文に属することを座標から確認する。
- ScrollPattern のスクロール比率を変更し、表示が落ち着いてから座標を再計測する。画面外の文は移動方向に探索し、範囲内に見つからなければ元の位置に戻す。
- Chrome の拡張機能 FocusHelper Web を無効化して Release 配布物をスタートアップのショートカットから起動した。Chrome 158 の検証ページで Ctrl+Alt+F、クリックによる日本語4行の強調、上下操作、画面外の次の段落の中央寄せ、Esc を確認。スクリーンショットから読み取った中央の差は1 px以内。通常の HTTPS ページでも英語の文選択と移動を確認。
- ページ内部の独立スクロール枠、iframe、別ブラウザー、DPI 切り替えはこの実装の実機確認範囲外。
