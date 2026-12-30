# Hero search aliases

`tencent-hero-aliases.json` is an offline, deduplicated search snapshot from Tencent's League of Legends `hero_list.js` feed. Entries keep `heroId` plus the feed's localized name, title, English alias, and keyword terms; the app aligns them to its own catalog by ID. On launch in a selection session, the app refreshes this data in the background with an 8 second timeout and retains the embedded or cached snapshot when the request fails.

Source: https://game.gtimg.cn/images/lol/act/img/js/heroList/hero_list.js
