## [1.120.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.119.0...v1.120.0) (2026-12-24)


### ✨ Features ✨

* **bookings:** refuse the same purchase twice ([#176](https://github.com/AtomiCloud/nitroso.zinc/issues/176)) ([3a95d91](https://github.com/AtomiCloud/nitroso.zinc/commit/3a95d916a81f326de74cc7e0ac52f6f321f3ff86))

## [1.119.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.118.1...v1.119.0) (2026-12-24)


### ✨ Features ✨

* **logging:** export listed values only ([#175](https://github.com/AtomiCloud/nitroso.zinc/issues/175)) ([ac9e8e3](https://github.com/AtomiCloud/nitroso.zinc/commit/ac9e8e33501ea536e1e85842402dc763a17270fe))

## [1.118.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.118.0...v1.118.1) (2026-12-24)


### 🐛 Bug Fixes 🐛

* **bookings:** apply the history floor to one booking's boost ([#173](https://github.com/AtomiCloud/nitroso.zinc/issues/173)) ([15ededc](https://github.com/AtomiCloud/nitroso.zinc/commit/15ededcd026ee189c45904ddf4680a6850c5d633))
* **payments:** free a diagnosis slot before answering ([#174](https://github.com/AtomiCloud/nitroso.zinc/issues/174)) ([64140d8](https://github.com/AtomiCloud/nitroso.zinc/commit/64140d80705279f071233f83254231e270c2e2ee))

## [1.118.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.117.1...v1.118.0) (2026-12-24)


### ✨ Features ✨

* **bookings:** let an admin boost a booking for free ([#172](https://github.com/AtomiCloud/nitroso.zinc/issues/172)) ([4c239cb](https://github.com/AtomiCloud/nitroso.zinc/commit/4c239cb731dd3fe2aead9cd4faad9ee47b10e544))

## [1.117.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.117.0...v1.117.1) (2026-12-24)


### 🐛 Bug Fixes 🐛

* **config:** use the support address as the OpenAPI contact email ([#170](https://github.com/AtomiCloud/nitroso.zinc/issues/170)) ([627103b](https://github.com/AtomiCloud/nitroso.zinc/commit/627103bd602f9b78db89e62daf7afe71d7770044))

## [1.117.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.116.0...v1.117.0) (2026-12-24)


### 🧪 Tests 🧪

* use made-up fixture values ([#169](https://github.com/AtomiCloud/nitroso.zinc/issues/169)) ([12fda9c](https://github.com/AtomiCloud/nitroso.zinc/commit/12fda9c55de0d1cc826d58ea1f603734f50f8fb3))

## [1.116.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.115.1...v1.116.0) (2026-12-24)


### ✨ Features ✨

* **invoices:** terminated tickets, card fee and rate from records, December 2026 on ([#164](https://github.com/AtomiCloud/nitroso.zinc/issues/164)) ([79b9920](https://github.com/AtomiCloud/nitroso.zinc/commit/79b9920b5d1e84b0f360a1fb8b9f22fddbb645f9))


### 🐛 Bug Fixes 🐛

* **booking:** keep bookings with an unclear KTMB payment off sale ([#165](https://github.com/AtomiCloud/nitroso.zinc/issues/165)) ([6b08f9e](https://github.com/AtomiCloud/nitroso.zinc/commit/6b08f9ec57e417688786c10ca690c04a323a454f))

## [1.115.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.115.0...v1.115.1) (2026-12-23)


### 🐛 Bug Fixes 🐛

* **withdrawals:** bind the verified return rows, not a later re-read ([#162](https://github.com/AtomiCloud/nitroso.zinc/issues/162) round 3) ([4b96082](https://github.com/AtomiCloud/nitroso.zinc/commit/4b960827e1eddc907ccf2f1e8ccc924b2180e5f5))
* **withdrawals:** follow-ups round 2, watch-only pacing and evidence ([88d3698](https://github.com/AtomiCloud/nitroso.zinc/commit/88d36983896948819073fb51303aeaba5b3805a9))
* **withdrawals:** pay by hand follow-ups after switch ON ([7692727](https://github.com/AtomiCloud/nitroso.zinc/commit/76927273d7d05f3d11cbeb2908bb738e0fe6b693))

## [1.115.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.114.0...v1.115.0) (2026-12-23)


### ✨ Features ✨

* **ops:** email the configured owner when KTMB wallet is empty ([1ca9673](https://github.com/AtomiCloud/nitroso.zinc/commit/1ca9673b41546373a037f7c2829c3675bfdd4cb2))


### 🐛 Bug Fixes 🐛

* **ops:** correct the wallet-empty email copy about refunds and repeat emails ([f2813b2](https://github.com/AtomiCloud/nitroso.zinc/commit/f2813b23c3bb56ae4d09994bb36a0a1486ffa0f0))

## [1.114.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.113.0...v1.114.0) (2026-12-23)


### 🐛 Bug Fixes 🐛

* **withdrawals:** final review, live refund evidence and late fences ([69bd3db](https://github.com/AtomiCloud/nitroso.zinc/commit/69bd3dbe7c0e3b069519f6f90996d702251b6b10))
* **withdrawals:** park an unbound settled refund from the first read ([a64414c](https://github.com/AtomiCloud/nitroso.zinc/commit/a64414c043cf815408f46032e58e35425788a3e7))
* **withdrawals:** resolve reads every refund fresh, fair watch ([4804cc4](https://github.com/AtomiCloud/nitroso.zinc/commit/4804cc4fb367937298ff17b536e219910dac9685))
* **withdrawals:** round 4 of late refunds and pay by hand Start ([c77442f](https://github.com/AtomiCloud/nitroso.zinc/commit/c77442fece501c43c4877b611ac2db273d4f884c))
* **withdrawals:** round 5 of pay by hand evidence and watch ([6aa50ec](https://github.com/AtomiCloud/nitroso.zinc/commit/6aa50ec80d5e97154b55010f1b0fce9cd9881e00))
* **withdrawals:** round 6 of pay by hand, the four blockers ([b7b7007](https://github.com/AtomiCloud/nitroso.zinc/commit/b7b70072a96d113710300eb4542527c350f53f64))
* **withdrawals:** round 7 of pay by hand, gaps inside B1 to B3 ([b89955b](https://github.com/AtomiCloud/nitroso.zinc/commit/b89955b92431c4faffe25cbe66201dfffd321a8b))


### 🧪 Tests 🧪

* **withdrawals:** commit florencia's round 7 acceptance assertions ([b8cbbc3](https://github.com/AtomiCloud/nitroso.zinc/commit/b8cbbc3d122cc97e5095bfb52ea0bd2e8b5d961a))

## [1.113.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.112.1...v1.113.0) (2026-12-23)


### 🐛 Bug Fixes 🐛

* free the slot on every failure after it is taken (round 3) ([0e3f4de](https://github.com/AtomiCloud/nitroso.zinc/commit/0e3f4de6b51e28f9aa6123f0db672a8eb7766797))


### 🧪 Tests 🧪

* **withdrawals:** write timestamptz with now() in pay-by-hand tests ([77fe653](https://github.com/AtomiCloud/nitroso.zinc/commit/77fe6539425de6dafe625de2f0bb7b83c02e7e39)), closes [#157](https://github.com/AtomiCloud/nitroso.zinc/issues/157)

## [1.112.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.112.0...v1.112.1) (2026-12-23)


### 🐛 Bug Fixes 🐛

* **withdrawals:** never return a part with an open late settlement ([5495151](https://github.com/AtomiCloud/nitroso.zinc/commit/5495151be0fbc48c34abfe863529c7a2455ee5e3))

## [1.112.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.111.0...v1.112.0) (2026-12-23)


### ✨ Features ✨

* **withdrawals:** owner resolve of a paid-after-failure part, re-find ([1e82131](https://github.com/AtomiCloud/nitroso.zinc/commit/1e821316ca354063608f889ae7fe09169fe20505)), closes [#4](https://github.com/AtomiCloud/nitroso.zinc/issues/4)


### 🐛 Bug Fixes 🐛

* **withdrawals:** fair watch, live refund kept, FAILED stored on parked ([a1fa9dc](https://github.com/AtomiCloud/nitroso.zinc/commit/a1fa9dc9a4eb9c2a2ca6273862839c92fea6cc86))
* **withdrawals:** find held and hand-paid PayNow late payments, resolve ([9ee96a0](https://github.com/AtomiCloud/nitroso.zinc/commit/9ee96a04257d967b764d080274484a58654fb5b7))
* **withdrawals:** old FAILED, parked release, retried PAID event ([4b41d54](https://github.com/AtomiCloud/nitroso.zinc/commit/4b41d54aaca146e459f7941483d1ea329f1a5f46))

## [1.111.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.110.1...v1.111.0) (2026-12-23)


### ✨ Features ✨

* **withdrawals:** hold a part before it is paid by hand ([3affd6a](https://github.com/AtomiCloud/nitroso.zinc/commit/3affd6a8753dd31e878141594d5cb55a781a4dba)), closes [#150](https://github.com/AtomiCloud/nitroso.zinc/issues/150) [#13](https://github.com/AtomiCloud/nitroso.zinc/issues/13)
* **withdrawals:** let an admin pay a part of a new withdrawal by hand ([1f20f2e](https://github.com/AtomiCloud/nitroso.zinc/commit/1f20f2e7960ec9aefc82a497abaee5839d99b108))


### 🐛 Bug Fixes 🐛

* **withdrawals:** close the pay-by-hand review gaps, add a switch ([435e26e](https://github.com/AtomiCloud/nitroso.zinc/commit/435e26e5024bf98fa78a20ea0f89b0c2702fe062))
* **withdrawals:** no hold takeover, checked late events, fail closed ([3998149](https://github.com/AtomiCloud/nitroso.zinc/commit/399814913096c2a88712c21a5f602825b6b990c6)), closes [#4](https://github.com/AtomiCloud/nitroso.zinc/issues/4)
* **withdrawals:** owner-only card cash-out, the switch gates Start ([c972a78](https://github.com/AtomiCloud/nitroso.zinc/commit/c972a786941ab2c7c13397f98a081a8edac8265d)), closes [#3](https://github.com/AtomiCloud/nitroso.zinc/issues/3)


### 🧪 Tests 🧪

* **withdrawals:** Approve to Airwallex PayNow has no owner rule ([db3345a](https://github.com/AtomiCloud/nitroso.zinc/commit/db3345ac801c0e7f3f43ab3f2d5e285e90005929))

## [1.110.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.110.0...v1.110.1) (2026-12-22)


### 🐛 Bug Fixes 🐛

* **withdrawals:** a new email claim clears the old hold ([44aa3b5](https://github.com/AtomiCloud/nitroso.zinc/commit/44aa3b5aab6135c1d5d8180714885d80ad6957ea))

## [1.110.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.109.0...v1.110.0) (2026-12-22)


### ✨ Features ✨

* **withdrawals:** attach the withdrawal receipt PDF to the email ([843f724](https://github.com/AtomiCloud/nitroso.zinc/commit/843f72420a943357b2256bb8243c2c83483cb31b))
* **withdrawals:** one admin list call with legs, customer and deadline ([bd96953](https://github.com/AtomiCloud/nitroso.zinc/commit/bd969532ca8fbd7eae92fc54e24e785eed848ea8))


### 🐛 Bug Fixes 🐛

* **withdrawals:** admin list search finds a leg's payout confirmation ([f838622](https://github.com/AtomiCloud/nitroso.zinc/commit/f838622d917a3cd7ea6f65618492f5db5f295872)), closes [#149](https://github.com/AtomiCloud/nitroso.zinc/issues/149)
* **withdrawals:** read the admin list fee once per call ([cae7a1b](https://github.com/AtomiCloud/nitroso.zinc/commit/cae7a1b41dc16c2fcf6ce1b580ab830ba81b99d8))
* **withdrawals:** register the admin list reader, read one snapshot ([93c1614](https://github.com/AtomiCloud/nitroso.zinc/commit/93c1614e0124809756215d436371e7b97653b5cc))
* **withdrawals:** render the receipt PDF in its own scope ([01b8e27](https://github.com/AtomiCloud/nitroso.zinc/commit/01b8e2767d427188f5652d9156da8d3a6bb42386))

## [1.109.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.108.0...v1.109.0) (2026-12-22)


### ✨ Features ✨

* **withdrawals:** show the card refund ARN and hold the email for it ([14e3943](https://github.com/AtomiCloud/nitroso.zinc/commit/14e39430d57bcc49fc164453e6937e67a2217ecf))


### 🐛 Bug Fixes 🐛

* **withdrawals:** expire held ARN emails and skip hand-paid legs ([5a987ad](https://github.com/AtomiCloud/nitroso.zinc/commit/5a987ad05425039c72b62e215326b1f2f706d2b5))

## [1.108.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.107.2...v1.108.0) (2026-12-22)


### 📜 Documentation 📜

* **withdrawals:** state the Apple Pay last 4 gap on the receipt ([d56e5c4](https://github.com/AtomiCloud/nitroso.zinc/commit/d56e5c41b5abd472e9cee81af26cee91db116727))


### ✨ Features ✨

* one PDF receipt per final withdrawal, all legs, with the ARN ([e9b8f0c](https://github.com/AtomiCloud/nitroso.zinc/commit/e9b8f0c0df9c3903692b47f28d81ca5c65717c9b))


### 🐛 Bug Fixes 🐛

* receipt money lines match the ledger, hand payments are neutral ([def5db7](https://github.com/AtomiCloud/nitroso.zinc/commit/def5db762dd0ba5e96e1c4d9a9d0ee867e2537ca))

## [1.107.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.107.1...v1.107.2) (2026-12-22)


### 🐛 Bug Fixes 🐛

* **withdrawals:** bound every email send and keep migration tools quiet ([ca97d8b](https://github.com/AtomiCloud/nitroso.zinc/commit/ca97d8bc54596daef6cee03b31b8c1953ec5be9a))
* **withdrawals:** make email delivery writes ownership-conditional ([8a5748f](https://github.com/AtomiCloud/nitroso.zinc/commit/8a5748fcd42b5dea169e0c0ba6293ea622bd0ce4))
* **withdrawals:** retry lost money emails, never resend uncertain ones ([5267397](https://github.com/AtomiCloud/nitroso.zinc/commit/526739792ef280b02122f1648fc7ac67a4b15431))

## [1.107.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.107.0...v1.107.1) (2026-12-22)


### 📜 Documentation 📜

* **withdrawals:** fix the paynow-approve note placement ([9a9b6c1](https://github.com/AtomiCloud/nitroso.zinc/commit/9a9b6c1251e2790557810c5cb375133c3861b37e))
* **withdrawals:** open card refund fee is pro rata on window payments ([13a962f](https://github.com/AtomiCloud/nitroso.zinc/commit/13a962ff5aa07a1cab7d40652d5bf97c629a016c))


### 🐛 Bug Fixes 🐛

* **withdrawals:** card refund fee counts on all window card payments ([250d4d4](https://github.com/AtomiCloud/nitroso.zinc/commit/250d4d4347ba85cd58ac5604e0ae8d487f3b41a0)), closes [#145](https://github.com/AtomiCloud/nitroso.zinc/issues/145)
* **withdrawals:** card refund fee counts on pooled payments only ([47926cf](https://github.com/AtomiCloud/nitroso.zinc/commit/47926cf0faabb807a511bacd3ec41b9d01f76e9c)), closes [#145](https://github.com/AtomiCloud/nitroso.zinc/issues/145)
* **withdrawals:** classic PayNow under FallbackOnly takes only non-card money ([dc19a2e](https://github.com/AtomiCloud/nitroso.zinc/commit/dc19a2e4e2f9b66017b7ea1c76b9aaf15feee9fb)), closes [#141](https://github.com/AtomiCloud/nitroso.zinc/issues/141)
* **withdrawals:** PayNow room counts young unknown money past a short refund window ([cb67a94](https://github.com/AtomiCloud/nitroso.zinc/commit/cb67a946da607707db3f1819e123edf568075bee)), closes [#145](https://github.com/AtomiCloud/nitroso.zinc/issues/145)
* **withdrawals:** PayNow room review fixes (allowance at approve, payNowRoom, one snapshot) ([b09b42c](https://github.com/AtomiCloud/nitroso.zinc/commit/b09b42ce6724bf998a87b9b2f2653dda9ddd227b)), closes [#145](https://github.com/AtomiCloud/nitroso.zinc/issues/145)
* **withdrawals:** PayNow room second review fixes (N1, N2, N3, N5) ([1b80c06](https://github.com/AtomiCloud/nitroso.zinc/commit/1b80c06977ab8dee01d71058a06a8f2453907f0c)), closes [#145](https://github.com/AtomiCloud/nitroso.zinc/issues/145)
* **withdrawals:** processing card refund fee counts on pooled payments ([9ff3808](https://github.com/AtomiCloud/nitroso.zinc/commit/9ff38083e10153f0706a0810a1c1c555a6edebe7)), closes [#145](https://github.com/AtomiCloud/nitroso.zinc/issues/145)

## [1.107.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.106.1...v1.107.0) (2026-12-22)


### 📜 Documentation 📜

* **withdrawals:** describe approve legDetail as selected, not sent ([1e8afb5](https://github.com/AtomiCloud/nitroso.zinc/commit/1e8afb58743b0ee3c39bde73db9f58f2fed1cf78)), closes [#140](https://github.com/AtomiCloud/nitroso.zinc/issues/140)
* **withdrawals:** PaymentSourceOf now decides the legacy pool ([f696b15](https://github.com/AtomiCloud/nitroso.zinc/commit/f696b156c9b7c5738222ef896b803ca0614e135d))


### ✨ Features ✨

* **withdrawals:** approve audit leg detail and card refund preview ([b08ab50](https://github.com/AtomiCloud/nitroso.zinc/commit/b08ab503e778eb20e1431d79209de2a0845023b2))
* **withdrawals:** rate-limit and cancel the card refund preview ([e9a9f3e](https://github.com/AtomiCloud/nitroso.zinc/commit/e9a9f3e730a5c5664170e16ae762badfce502f2f))
* **withdrawals:** remake legacy pending withdrawals as pieces ([54206f6](https://github.com/AtomiCloud/nitroso.zinc/commit/54206f6b8d39805f995a97cfc9f90276efe853d3))
* **withdrawals:** say if each previewed card refund is a card payment ([3597434](https://github.com/AtomiCloud/nitroso.zinc/commit/35974348fc2e9e5e6daefdcb40a44a7f4335df03))


### 🐛 Bug Fixes 🐛

* **wallets:** close two proof pass gaps next to deleted bookings ([8a081f2](https://github.com/AtomiCloud/nitroso.zinc/commit/8a081f21c2e889ab3f86991ff6eda0e2c8cfd08c))
* **withdrawals:** harden remake resume, rail rule and audit row ([c83b669](https://github.com/AtomiCloud/nitroso.zinc/commit/c83b669dc0985d8030ffe631e0930afe781265c1)), closes [zinc#139](https://github.com/AtomiCloud/zinc/issues/139)
* **withdrawals:** leave blocked money alone when remaking ([6fb1f85](https://github.com/AtomiCloud/nitroso.zinc/commit/6fb1f85e27ae17470682432093edc4f23a5ceb29))
* **withdrawals:** legacy card-refund pool holds card payments only ([8bdcb02](https://github.com/AtomiCloud/nitroso.zinc/commit/8bdcb026300c9bb3330ff02a17bd4ec2716cca83))
* say what happened in the remake-as-pieces email ([1d24b00](https://github.com/AtomiCloud/nitroso.zinc/commit/1d24b003c224d25c46863f863d576dbe13a13f9f))
* **wallets:** settle refused wallets with proof from their bookings ([e66585d](https://github.com/AtomiCloud/nitroso.zinc/commit/e66585d562a46b351dee7b04642b3d71fb6d5223))

## [1.106.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.106.0...v1.106.1) (2026-12-22)


### 🐛 Bug Fixes 🐛

* **wallets:** convert refused wallets whose twins hold identical pieces ([811c084](https://github.com/AtomiCloud/nitroso.zinc/commit/811c084310f611bd4c53cbdb91eb2f4cd83a54e2))

## [1.106.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.105.2...v1.106.0) (2026-12-22)


### ✨ Features ✨

* **cash-float:** owner-only cash float overview with an editable exclusion list ([2a5b06a](https://github.com/AtomiCloud/nitroso.zinc/commit/2a5b06a0c79dc70e0b66f1a707dfd45efd571641))


### 🐛 Bug Fixes 🐛

* **cash-float:** per-part counts, problem title, timeout ([2161702](https://github.com/AtomiCloud/nitroso.zinc/commit/21617029e34e4ff7e55beab7e59fe9518c204f05))

## [1.105.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.105.1...v1.105.2) (2026-12-21)


### 🐛 Bug Fixes 🐛

* accept a slice that matches its lot's effective class ([2fbaf1b](https://github.com/AtomiCloud/nitroso.zinc/commit/2fbaf1bc76174b6b32e329c1f8a9a6d1cd2344e5))
* let old unknown-source pieces leave by PayNow ([401d91f](https://github.com/AtomiCloud/nitroso.zinc/commit/401d91f121d89e9abd62a4399754558269967beb))

## [1.105.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.105.0...v1.105.1) (2026-12-21)


### 🐛 Bug Fixes 🐛

* **booking:** refuse Refund and Cancel of a Pending booking that already has a bought ticket ([f08bf70](https://github.com/AtomiCloud/nitroso.zinc/commit/f08bf70098a54af3d1e66266d0512e5f72e4e2aa))

## [1.105.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.104.0...v1.105.0) (2026-12-21)


### ✨ Features ✨

* **wallets:** group refused wallets by ambiguity shape in the count ([deccf02](https://github.com/AtomiCloud/nitroso.zinc/commit/deccf022f63462995aaf02bde73f3a052e6cdb22))


### 🐛 Bug Fixes 🐛

* **wallets:** let a read settle only what it can settle for good ([0fccfa8](https://github.com/AtomiCloud/nitroso.zinc/commit/0fccfa8e1b6066cb20434dc04b030d19c857317d))
* **wallets:** link legacy close rows to bookings so pieces convert ([71f1bb5](https://github.com/AtomiCloud/nitroso.zinc/commit/71f1bb5e8828220d31d0b4ed49d3f86db3b1850f))
* **wallets:** never lock a customer out of both withdrawal forms ([d4f1dfe](https://github.com/AtomiCloud/nitroso.zinc/commit/d4f1dfeab78d3e653733a9327d4be74128c86d2c)), closes [#1](https://github.com/AtomiCloud/nitroso.zinc/issues/1) [#2](https://github.com/AtomiCloud/nitroso.zinc/issues/2)
* **wallets:** never settle an amount-only match by outcome ([a012fc9](https://github.com/AtomiCloud/nitroso.zinc/commit/a012fc9834cf67b12b1cd75bdfe535e16252cb4a))
* **wallets:** tighten D1 matching and the fallback after review ([ab54870](https://github.com/AtomiCloud/nitroso.zinc/commit/ab54870d9af2db12fdb08aa23acec191fe984023))

## [1.104.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.103.0...v1.104.0) (2026-12-21)


### ✨ Features ✨

* **transactions:** expose source and payment display metadata ([fa617f0](https://github.com/AtomiCloud/nitroso.zinc/commit/fa617f0ffa7ad99103a12727e0f4e922d401e0be))


### 🐛 Bug Fixes 🐛

* **transactions:** choose coherent sources and gate releases on tests ([3e22d8f](https://github.com/AtomiCloud/nitroso.zinc/commit/3e22d8ff3e27e5b96954a1888e521b97dc44fee6))
* **transactions:** validate source ownership and narrow read columns ([656c25c](https://github.com/AtomiCloud/nitroso.zinc/commit/656c25c3faf83d83b3849884366c14f79742a867))

## [1.103.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.102.1...v1.103.0) (2026-12-21)


### 🧪 Tests 🧪

* **withdrawals:** match the owner's S$3.50 trip quote ([6649ba9](https://github.com/AtomiCloud/nitroso.zinc/commit/6649ba9ae0bf92b1621cb13ea1ffd1c65a42791c))
* **withdrawals:** prove continuation from S$9 balance ([7515dcb](https://github.com/AtomiCloud/nitroso.zinc/commit/7515dcb647ebdca9ae2f49063f527e263eaa14cf))

## [1.102.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.102.0...v1.102.1) (2026-12-21)


### 🐛 Bug Fixes 🐛

* **payments:** explain failed top-ups safely ([a7d5989](https://github.com/AtomiCloud/nitroso.zinc/commit/a7d598933b084e5b933576a03b8165ec4fbd45af))
* **payments:** keep cached diagnoses unverified ([f9e0511](https://github.com/AtomiCloud/nitroso.zinc/commit/f9e051138d8cdd1fad0889dc9ba89c41b8816a4b))
* **payments:** prove no-charge claims and isolate diagnosis ([4516aa2](https://github.com/AtomiCloud/nitroso.zinc/commit/4516aa28b131ef4428ecfd895ee764e012a81e53))

## [1.102.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.101.0...v1.102.0) (2026-12-20)


### ✨ Features ✨

* **payments:** expose minimum top-up per payment method ([a787cf8](https://github.com/AtomiCloud/nitroso.zinc/commit/a787cf8e221527f3f17026bee459b0f73cc784f0))


### 🧪 Tests 🧪

* **withdrawals:** prove owner scripts with S$5 card top-ups ([8cd142f](https://github.com/AtomiCloud/nitroso.zinc/commit/8cd142fd420d651e603d5340cae059405cbb8cfc))

## [1.101.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.100.0...v1.101.0) (2026-12-20)


### ✨ Features ✨

* **payments:** configurable minimum top-up (Payment:MinDepositAmount) ([6455e06](https://github.com/AtomiCloud/nitroso.zinc/commit/6455e06522d205c8060ea50b9c093d7d742f6c88))


### 🐛 Bug Fixes 🐛

* **payments:** min top-up must be whole cents a top-up can reach ([97cf4ae](https://github.com/AtomiCloud/nitroso.zinc/commit/97cf4ae0a0726fe5a79bdf1a7cbb15681d835998))


### 🧪 Tests 🧪

* **withdrawals:** cheap test with two card refunds (1/1/1 in, book 2) ([2496601](https://github.com/AtomiCloud/nitroso.zinc/commit/2496601858ce8ca81a0cc3b15232bd20e9d023c4))

## [1.100.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.99.0...v1.100.0) (2026-12-20)


### 🧪 Tests 🧪

* **withdrawals:** owner complex wallet scenario on real postgres ([0bcc52a](https://github.com/AtomiCloud/nitroso.zinc/commit/0bcc52a841f7ce1a3a23505d4662ea8fba65ed03))

## [1.99.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.98.1...v1.99.0) (2026-12-20)


### ✨ Features ✨

* **withdrawals:** back to card, one choice over every card source ([a70ffeb](https://github.com/AtomiCloud/nitroso.zinc/commit/a70ffeb444c073b198df9298b24bc013f5818de7))


### 🐛 Bug Fixes 🐛

* **withdrawals:** name wallet refunds by wallet in emails and ledger ([a7416da](https://github.com/AtomiCloud/nitroso.zinc/commit/a7416da6e399501d303259aa5398a2f6c3139751)), closes [#125](https://github.com/AtomiCloud/nitroso.zinc/issues/125)
* **withdrawals:** older wallet legs take their wallet from the source ([f1ae25c](https://github.com/AtomiCloud/nitroso.zinc/commit/f1ae25c8870c6b3a5311996e4a29da71084f1d68)), closes [#125](https://github.com/AtomiCloud/nitroso.zinc/issues/125)

## [1.98.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.98.0...v1.98.1) (2026-12-20)


### 🐛 Bug Fixes 🐛

* **swagger:** reuse the Fees FeeSpecRes in withdrawal pieces so swagger.json generates ([a4c167e](https://github.com/AtomiCloud/nitroso.zinc/commit/a4c167ee098cfc7dafc168f86115788d17b42f7e))

## [1.98.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.97.0...v1.98.0) (2026-12-20)


### ✨ Features ✨

* group Google Pay payments into one withdraw source per brand ([db68f87](https://github.com/AtomiCloud/nitroso.zinc/commit/db68f87a398363967d3d0c3bcb79ce312ae25969))


### 🧪 Tests 🧪

* old per-token source key still approves to its own intent ([dc7c22c](https://github.com/AtomiCloud/nitroso.zinc/commit/dc7c22c505c49644a609440b0134773ef1cdee17))

## [1.97.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.96.1...v1.97.0) (2026-12-19)


### ✨ Features ✨

* firstTopUpAt and lastTopUpAt on card withdrawal sources ([#122](https://github.com/AtomiCloud/nitroso.zinc/issues/122)) ([ac9bbdf](https://github.com/AtomiCloud/nitroso.zinc/commit/ac9bbdf109e9230114224c606d0a4ca77cdf63d6))

## [1.96.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.96.0...v1.96.1) (2026-12-19)


### 🐛 Bug Fixes 🐛

* date a late-credited deposit at the payment's paid time ([#121](https://github.com/AtomiCloud/nitroso.zinc/issues/121)) ([0328819](https://github.com/AtomiCloud/nitroso.zinc/commit/0328819c6ed54b50787e0a3cffae9187ca790463))

## [1.96.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.95.0...v1.96.0) (2026-12-19)


### ✨ Features ✨

* auto-reconcile safety net — 20/min global Airwallex budget, 429 pause, 3-day give-up; ack other env's webhooks ([#120](https://github.com/AtomiCloud/nitroso.zinc/issues/120)) ([d4e5d6d](https://github.com/AtomiCloud/nitroso.zinc/commit/d4e5d6dccbf8339b32211443ba4744cea41227bd))

## [1.95.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.94.0...v1.95.0) (2026-12-19)


### ✨ Features ✨

* automatic reconcile worker settles in-flight payouts every minute ([#119](https://github.com/AtomiCloud/nitroso.zinc/issues/119)) ([d0aa55e](https://github.com/AtomiCloud/nitroso.zinc/commit/d0aa55e06a85688f8f9f72fa9b9606c07491bf32))

## [1.94.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.93.0...v1.94.0) (2026-12-19)


### ✨ Features ✨

* types filter on the admin audit read API ([#118](https://github.com/AtomiCloud/nitroso.zinc/issues/118)) ([ef092f5](https://github.com/AtomiCloud/nitroso.zinc/commit/ef092f5b750edee213ee4abb5691c6e93780f72a))

## [1.93.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.92.1...v1.93.0) (2026-12-19)


### ✨ Features ✨

* analysis money figures are owner-only (admins get null) ([#117](https://github.com/AtomiCloud/nitroso.zinc/issues/117)) ([26712dd](https://github.com/AtomiCloud/nitroso.zinc/commit/26712ddf4382a0d27c8a3575169bac5eab042475))

## [1.92.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.92.0...v1.92.1) (2026-12-19)


### 🐛 Bug Fixes 🐛

* prove a legacy stuck-Pending PayNow payout dead before it can be released ([#116](https://github.com/AtomiCloud/nitroso.zinc/issues/116)) ([4c58fc2](https://github.com/AtomiCloud/nitroso.zinc/commit/4c58fc28169cb7bde0983245c5ad96948962bf7c)), closes [#113](https://github.com/AtomiCloud/nitroso.zinc/issues/113)

## [1.92.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.91.0...v1.92.0) (2026-12-19)


### ✨ Features ✨

* refund rejected by card returns the money and makes it PayNow-able ([#113](https://github.com/AtomiCloud/nitroso.zinc/issues/113)) ([b9b5b18](https://github.com/AtomiCloud/nitroso.zinc/commit/b9b5b18153532e891d795e3abfd5391e31c80cf0)), closes [#110](https://github.com/AtomiCloud/nitroso.zinc/issues/110) [#111](https://github.com/AtomiCloud/nitroso.zinc/issues/111) [#112](https://github.com/AtomiCloud/nitroso.zinc/issues/112) [#114](https://github.com/AtomiCloud/nitroso.zinc/issues/114)

## [1.91.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.90.0...v1.91.0) (2026-12-19)


### ✨ Features ✨

* owner vs admin staff roles managed inside zinc ([#114](https://github.com/AtomiCloud/nitroso.zinc/issues/114)) ([c799592](https://github.com/AtomiCloud/nitroso.zinc/commit/c7995928dd6a8e327d6bb700bd3e98d2f0f96f0a))

## [1.90.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.89.0...v1.90.0) (2026-12-19)


### ✨ Features ✨

* audit booking money and pricing changes; manual card refund email; claim-holder mark-paid; Retry-After and min withdrawal in the API ([#115](https://github.com/AtomiCloud/nitroso.zinc/issues/115)) ([8f4612c](https://github.com/AtomiCloud/nitroso.zinc/commit/8f4612c239ac7469ce5631b8ab2d48fc995b8975))

## [1.89.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.88.0...v1.89.0) (2026-12-19)


### ✨ Features ✨

* append-only admin money audit trail with owner-only read API ([#112](https://github.com/AtomiCloud/nitroso.zinc/issues/112)) ([06530a4](https://github.com/AtomiCloud/nitroso.zinc/commit/06530a4bcd0a020bfb077d9b541e655dec45f96d))

## [1.88.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.87.5...v1.88.0) (2026-12-19)


### ✨ Features ✨

* email the customer when a legacy card refund withdrawal completes ([#111](https://github.com/AtomiCloud/nitroso.zinc/issues/111)) ([b1bde72](https://github.com/AtomiCloud/nitroso.zinc/commit/b1bde72aac39758e21acf84e024107c38b5d60c7))

## [1.87.5](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.87.4...v1.87.5) (2026-12-19)


### 🐛 Bug Fixes 🐛

* card, unknown and reversed funding never becomes PayNow cash (review [#2](https://github.com/AtomiCloud/nitroso.zinc/issues/2) [#3](https://github.com/AtomiCloud/nitroso.zinc/issues/3) [#6](https://github.com/AtomiCloud/nitroso.zinc/issues/6)) ([#109](https://github.com/AtomiCloud/nitroso.zinc/issues/109)) ([735b7f4](https://github.com/AtomiCloud/nitroso.zinc/commit/735b7f44d84d33802fbf8f55d035a6dc515e91a4)), closes [#108](https://github.com/AtomiCloud/nitroso.zinc/issues/108) [#108](https://github.com/AtomiCloud/nitroso.zinc/issues/108)

## [1.87.4](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.87.3...v1.87.4) (2026-12-19)


### 🐛 Bug Fixes 🐛

* manual mark-paid of a returned card leg needs a durable claim; a refund settling after its return is a finance incident ([#106](https://github.com/AtomiCloud/nitroso.zinc/issues/106)) ([9c0add7](https://github.com/AtomiCloud/nitroso.zinc/commit/9c0add7d7170fb2b4c25be213a12be2831545bda)), closes [#108](https://github.com/AtomiCloud/nitroso.zinc/issues/108)

## [1.87.3](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.87.2...v1.87.3) (2026-12-18)


### 🐛 Bug Fixes 🐛

* harden legacy withdrawal reject, approve, re-drive and promo paths ([#4](https://github.com/AtomiCloud/nitroso.zinc/issues/4) [#5](https://github.com/AtomiCloud/nitroso.zinc/issues/5) [#7](https://github.com/AtomiCloud/nitroso.zinc/issues/7) [#8](https://github.com/AtomiCloud/nitroso.zinc/issues/8)) ([#110](https://github.com/AtomiCloud/nitroso.zinc/issues/110)) ([969eba1](https://github.com/AtomiCloud/nitroso.zinc/commit/969eba143edce62b854954def7dbec027060b0a6))

## [1.87.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.87.1...v1.87.2) (2026-12-18)


### 🐛 Bug Fixes 🐛

* minimum withdrawal, strict legacy amounts, deposit intents bound to the caller, per-user limits ([#107](https://github.com/AtomiCloud/nitroso.zinc/issues/107)) ([63edeb6](https://github.com/AtomiCloud/nitroso.zinc/commit/63edeb616051dd96e01a0e920a888ca3c961829b)), closes [#10](https://github.com/AtomiCloud/nitroso.zinc/issues/10) [#12](https://github.com/AtomiCloud/nitroso.zinc/issues/12) [#16](https://github.com/AtomiCloud/nitroso.zinc/issues/16) [#10](https://github.com/AtomiCloud/nitroso.zinc/issues/10) [#16](https://github.com/AtomiCloud/nitroso.zinc/issues/16) [#12](https://github.com/AtomiCloud/nitroso.zinc/issues/12)

## [1.87.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.87.0...v1.87.1) (2026-12-18)


### 🐛 Bug Fixes 🐛

* protect financial evidence from deletes; harden Airwallex webhook replay and refund binding ([#9](https://github.com/AtomiCloud/nitroso.zinc/issues/9), [#11](https://github.com/AtomiCloud/nitroso.zinc/issues/11)) ([#108](https://github.com/AtomiCloud/nitroso.zinc/issues/108)) ([75eb5f1](https://github.com/AtomiCloud/nitroso.zinc/commit/75eb5f11f8b2900c239a5c352035f80ad71d462b))

## [1.87.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.86.0...v1.87.0) (2026-12-18)


### ✨ Features ✨

* **withdrawals:** professional branded PayNow payout receipt + matching email ([#105](https://github.com/AtomiCloud/nitroso.zinc/issues/105)) ([82e9d24](https://github.com/AtomiCloud/nitroso.zinc/commit/82e9d245b3381044919d6244007d1d02e33ae66f))

## [1.86.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.85.1...v1.86.0) (2026-12-18)


### ✨ Features ✨

* fair-share withdrawal fee when a card refund leg fails ([#104](https://github.com/AtomiCloud/nitroso.zinc/issues/104)) ([3c217e5](https://github.com/AtomiCloud/nitroso.zinc/commit/3c217e5b8c717822cd8f7535db1aa8576da8af4e))

## [1.85.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.85.0...v1.85.1) (2026-12-18)


### 🐛 Bug Fixes 🐛

* send every Airwallex amount with exactly two decimals (PayNow 011) ([#103](https://github.com/AtomiCloud/nitroso.zinc/issues/103)) ([7d395f5](https://github.com/AtomiCloud/nitroso.zinc/commit/7d395f52a9230294f9c621b0b7e48fd6fc3bef12))

## [1.85.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.84.0...v1.85.0) (2026-12-18)


### ✨ Features ✨

* **withdrawals:** deliver per-leg receipts and connect pieces emails ([39bfa77](https://github.com/AtomiCloud/nitroso.zinc/commit/39bfa772d402b39f5faa65fc5da0298f78d219ea))
* **withdrawals:** single-source withdrawals (one card or PayNow per withdrawal) ([963fd63](https://github.com/AtomiCloud/nitroso.zinc/commit/963fd63902eebdbe24a17e68931f3f27a173cb56))


### 🐛 Bug Fixes 🐛

* **withdrawals:** deliver sibling receipts independently and fence stale notices ([b9740cd](https://github.com/AtomiCloud/nitroso.zinc/commit/b9740cd8af5fc8bca6f02794868e65fb50b5f930))
* **withdrawals:** park a stuck card-leg return whatever stopped it ([5644f76](https://github.com/AtomiCloud/nitroso.zinc/commit/5644f763d0e0fbd6c61f237ef4256c8fa9917a5e))
* **withdrawals:** replay v1 creates, always send the returned-money notice, sweep pending returns ([9e17a74](https://github.com/AtomiCloud/nitroso.zinc/commit/9e17a7455b83b4ee7d31e58f995f5dd481e9c4b7))

## [1.84.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.83.0...v1.84.0) (2026-12-18)


### ✨ Features ✨

* **withdrawals:** leg-by-leg withdrawal emails and the upgrade cancel tool ([d244675](https://github.com/AtomiCloud/nitroso.zinc/commit/d2446758150fa5f595cfeebc503b75efe39feb6c))


### 🐛 Bug Fixes 🐛

* **withdrawals:** ambiguity check queries equal-amount siblings in every reserve-holding status ([0f36ef2](https://github.com/AtomiCloud/nitroso.zinc/commit/0f36ef26abd5d3daca2abd099cf589e0650270ef))
* **withdrawals:** ambiguity guard reads every reserve-holding status in one query ([6319e2b](https://github.com/AtomiCloud/nitroso.zinc/commit/6319e2b91876695db7da2ecf134abe5b6a805b49))
* **withdrawals:** ambiguity guard, final-snapshot check and email polish for the upgrade cancel ([c99a85b](https://github.com/AtomiCloud/nitroso.zinc/commit/c99a85bda163b2c1932c019edbc6fb04ca0d3dbd))
* **withdrawals:** fee-only completion, notice to current address, receipt wording ([5e22104](https://github.com/AtomiCloud/nitroso.zinc/commit/5e22104eb5a58ca87b3e73ae75c405ca16b81acf))
* **withdrawals:** page all pending rows for the ambiguity check, recheck before cancel, validate recipient before claim ([5ccb9b0](https://github.com/AtomiCloud/nitroso.zinc/commit/5ccb9b0a47fe031e2dee5d633976a47e8f1e795a))
* **withdrawals:** strict piece mode, per-id scopes and receipt guard for the upgrade cancel ([7848204](https://github.com/AtomiCloud/nitroso.zinc/commit/7848204ea5a198e03d3f7612bd9f5be7a4bd0eb6))

## [1.83.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.82.0...v1.83.0) (2026-12-18)


### ✨ Features ✨

* **withdrawals:** execute mixed legs with fenced callbacks and failover ([4fa2a36](https://github.com/AtomiCloud/nitroso.zinc/commit/4fa2a36ca6a0c8d8d89439ddf86d7dbca3450244))


### 🐛 Bug Fixes 🐛

* **withdrawals:** fence dispatches and recover authoritative leg outcomes ([5cd2716](https://github.com/AtomiCloud/nitroso.zinc/commit/5cd2716c561d9a867a2cabe87df6fc3d2a3e6be9))
* **withdrawals:** fence each executable leg beneficiary on approval ([e3d85a1](https://github.com/AtomiCloud/nitroso.zinc/commit/e3d85a1017a4a6c3c6385d8aa5c3434b1449e35e))
* **withdrawals:** refuse pieces approval to any token carrying tin ([37ac36f](https://github.com/AtomiCloud/nitroso.zinc/commit/37ac36f73c7429601bf2560a701fcf5e6a86a594))
* **withdrawals:** reject null approval snapshot entries ([75a5caf](https://github.com/AtomiCloud/nitroso.zinc/commit/75a5cafcdaa9bd899fe6e7bf3b1c1d70ca48a505))

## [1.82.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.81.0...v1.82.0) (2026-12-18)


### ✨ Features ✨

* **withdrawals:** create and cancel quoted piece withdrawals ([00c99ae](https://github.com/AtomiCloud/nitroso.zinc/commit/00c99ae21eae3fd55f6ff80e48a317fc569130e8))
* **withdrawals:** replay create requests and expose executable legs ([aa8a5b4](https://github.com/AtomiCloud/nitroso.zinc/commit/aa8a5b482ebb630a03ad171cf43bce96a88f0cbc))
* **withdrawals:** scope staff PayNow detail updates ([9817634](https://github.com/AtomiCloud/nitroso.zinc/commit/98176345961cedd345f2c6f0929edc474c47b7a9))


### 🐛 Bug Fixes 🐛

* **withdrawals:** freeze attempted beneficiaries and expose create identity ([6022d1a](https://github.com/AtomiCloud/nitroso.zinc/commit/6022d1aef31ebd8ccc6394d37bc6da9ce5248084))
* **withdrawals:** keep nested leg failure signals consistent ([a18cc13](https://github.com/AtomiCloud/nitroso.zinc/commit/a18cc13728278d5eb317a2071771795dc7707856))
* **withdrawals:** match leg rail responses and reject zero net ([d8c45bf](https://github.com/AtomiCloud/nitroso.zinc/commit/d8c45bfa79aac99ddc1f9d2bda492e4d0a80ae82))
* **withdrawals:** preserve accepted details across delivery failures ([4a5eacb](https://github.com/AtomiCloud/nitroso.zinc/commit/4a5eacb9577921996da5c9eed3af94f3e0965d1b))
* **withdrawals:** validate retries and preserve customer error contracts ([cdfae10](https://github.com/AtomiCloud/nitroso.zinc/commit/cdfae10d2fac7fc70fec59fdc811b141f8d5ac6b))

## [1.81.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.80.0...v1.81.0) (2026-12-18)


### ✨ Features ✨

* **withdrawals:** BuildQuoteInput, service tests ([76f0092](https://github.com/AtomiCloud/nitroso.zinc/commit/76f00921750ad490d997fabdd73c7cc27fda4fe0))
* **withdrawals:** exhaustive per-intent sync for approve (4 at a time, per-intent freshness and fetchedAt) ([2317fec](https://github.com/AtomiCloud/nitroso.zinc/commit/2317fecf577bd0b74837950d563fc71117007965))
* **withdrawals:** persist money legs and exact slices ([f862dbd](https://github.com/AtomiCloud/nitroso.zinc/commit/f862dbd607f494da45fdb5cc43700143c0ed72cc))
* **withdrawals:** persist wallet-scoped create request identities ([a19d362](https://github.com/AtomiCloud/nitroso.zinc/commit/a19d362156c7300aa990dd00cfcc6eb361e22bbb))
* **withdrawals:** withdrawable pieces quoter and quote API (wip) ([b379df2](https://github.com/AtomiCloud/nitroso.zinc/commit/b379df26360522ba960b3dd291e7d82233993af3))


### 🐛 Bug Fixes 🐛

* **withdrawals:** batch reads are aged from the batch start at answer time ([2b11795](https://github.com/AtomiCloud/nitroso.zinc/commit/2b117955278d43e0045ff274075a21ce62aca844))
* **withdrawals:** customer sync deadline is soft, an in-flight chunk keeps its sibling reads ([9126e98](https://github.com/AtomiCloud/nitroso.zinc/commit/9126e9826ec4b35eab3e3841c1308d0aca6d5008))
* **withdrawals:** every gateway-stated capture figure bounds the refund room ([e0626a2](https://github.com/AtomiCloud/nitroso.zinc/commit/e0626a2be7e29d461e1c2ad2a6b2bdccb7b470ce))
* **wallets:** fail closed for exact mutations while disabled ([1ab3e6c](https://github.com/AtomiCloud/nitroso.zinc/commit/1ab3e6c8f9df58a3b7387e60796f3ad771c8a756))
* **withdrawals:** invalidate stale wallet claim snapshots ([bfa6182](https://github.com/AtomiCloud/nitroso.zinc/commit/bfa6182b31c32a4844fa23ae20908d9c0317089b))
* **withdrawals:** keep completed intent reads on timeout, cancelled refunds hold no room ([c8ecb10](https://github.com/AtomiCloud/nitroso.zinc/commit/c8ecb10876442c5ad8c60edc07eb1a48367f88ce))
* **withdrawals:** monotonic cache age, bounded ambiguous capture, amount_below_fee, card window cap ([94e0746](https://github.com/AtomiCloud/nitroso.zinc/commit/94e07462390cfd46e6165c2a91a168bf08891e9e))
* **withdrawals:** per-intent room and sync cache, no card room without gateway history ([dd2797f](https://github.com/AtomiCloud/nitroso.zinc/commit/dd2797fcd0ab5d1074e75d0a4d7ae1638d350caa))
* **withdrawals:** preserve reserve provenance and rollback state ([67e0b03](https://github.com/AtomiCloud/nitroso.zinc/commit/67e0b03a6187c3a49904a99bc670fa1fa2b5a320))
* **withdrawals:** read the fee in force after the gateway sync ([d7f638e](https://github.com/AtomiCloud/nitroso.zinc/commit/d7f638e1047c9996ca5d5f83a1a24e110ea90190))
* **withdrawals:** remember reads as they complete, rotate through stale intents, replacement quotes issued now ([89f21d6](https://github.com/AtomiCloud/nitroso.zinc/commit/89f21d69c9cfcbdb6e9840071ce1497cd968d329))
* **withdrawals:** review fixes for pieces quote (signed quoteHash, whole cents, shared intent room, sync cache, ambient tx) ([3f631f6](https://github.com/AtomiCloud/nitroso.zinc/commit/3f631f66c41666dc56a3ae8a34cfacbbf4e5d733))
* **withdrawals:** separate wait and read budgets, sample age after the snapshot ([1ed5742](https://github.com/AtomiCloud/nitroso.zinc/commit/1ed57428360b4aa73df50c18a45eaa1251411b14))
* **withdrawals:** sequence-ordered sync facts, cancelled refresh marks stale, ignore uncaptured duplicate rows ([ab9812d](https://github.com/AtomiCloud/nitroso.zinc/commit/ab9812df31352666372ba9654eea17e5875525e2))
* **withdrawals:** serialise gateway reads per wallet so sequence order is observation order ([00b6bb3](https://github.com/AtomiCloud/nitroso.zinc/commit/00b6bb3c92ced989fbe50c6219e4d1ccf27dc702))
* **withdrawals:** skipped-fresh facts re-aged at answer time, rotate by last attempt ([4b27ab3](https://github.com/AtomiCloud/nitroso.zinc/commit/4b27ab3e68d694b836d1aee0232b71d090ec22a5))
* **withdrawals:** sync cache ordering and suspect entries, sibling fragments on one intent ([35c639d](https://github.com/AtomiCloud/nitroso.zinc/commit/35c639deaafda202aa661ce5507ac47fd0f67593))
* **withdrawals:** sync failure markers, lot-less sibling payments on an intent ([cdae541](https://github.com/AtomiCloud/nitroso.zinc/commit/cdae541871fd7a4cf0fc2c69fd415d6e85b66597))
* **withdrawals:** validate absorbed leg accounting ([112896f](https://github.com/AtomiCloud/nitroso.zinc/commit/112896f415765f4d311eac46e936dbac8cfafd4e))


### 🧪 Tests 🧪

* **withdrawals:** cover leg persistence and wallet races ([6895b82](https://github.com/AtomiCloud/nitroso.zinc/commit/6895b82753a27b168c416cff833c670763a628a2))
* **withdrawals:** make the sync tests independent of machine load ([b3c530d](https://github.com/AtomiCloud/nitroso.zinc/commit/b3c530df485142d2f97128e220b759c19cc1325c))
* **withdrawals:** sync, API shape and live repository tests for pieces ([509bd4f](https://github.com/AtomiCloud/nitroso.zinc/commit/509bd4f026b245fb42e844dce8ea1273270afc25))
* **withdrawals:** verify strict leg persistence in Postgres ([3a96d94](https://github.com/AtomiCloud/nitroso.zinc/commit/3a96d94d8b42ea502897a6d4dc375163da16ac14))

## [1.80.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.79.2...v1.80.0) (2026-12-18)


### ✨ Features ✨

* **withdrawals:** collect the PayNow payee's full legal name on withdrawal requests ([#102](https://github.com/AtomiCloud/nitroso.zinc/issues/102)) ([c8c62fb](https://github.com/AtomiCloud/nitroso.zinc/commit/c8c62fb7f58dd72f675e1397ca616ce9004b5b1d))

## [1.79.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.79.1...v1.79.2) (2026-12-18)


### 🐛 Bug Fixes 🐛

* **withdrawals:** pin the Airwallex API version on PayNow transfer calls ([#101](https://github.com/AtomiCloud/nitroso.zinc/issues/101)) ([e69ae08](https://github.com/AtomiCloud/nitroso.zinc/commit/e69ae08a87f69e91ec0dfda2dce8b70bd54982b2))

## [1.79.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.79.0...v1.79.1) (2026-12-18)


### 🐛 Bug Fixes 🐛

* **db:** prune idle pooled connections before Neon suspends the compute ([#99](https://github.com/AtomiCloud/nitroso.zinc/issues/99)) ([02dfaab](https://github.com/AtomiCloud/nitroso.zinc/commit/02dfaabb183e3f40691e5af6954ec896101b12f1))
* **payments:** run Airwallex background syncs on one pod with jitter and 429 backoff; targeted credited-payment resync ([#98](https://github.com/AtomiCloud/nitroso.zinc/issues/98)) ([3ec244e](https://github.com/AtomiCloud/nitroso.zinc/commit/3ec244e93e7d98067dbad563a69e3a2dc1138cd9))

## [1.79.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.78.1...v1.79.0) (2026-12-18)


### ✨ Features ✨

* **payments:** record the payment method and card on every payment ([#89](https://github.com/AtomiCloud/nitroso.zinc/issues/89)) ([69d3609](https://github.com/AtomiCloud/nitroso.zinc/commit/69d36098ca4eabb04681672587da198a675209ae))

## [1.78.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.78.0...v1.78.1) (2026-12-18)


### 🐛 Bug Fixes 🐛

* **payments:** live Airwallex only in prod or by explicit AllowLive opt-in, enforced at startup ([#95](https://github.com/AtomiCloud/nitroso.zinc/issues/95)) ([106ce21](https://github.com/AtomiCloud/nitroso.zinc/commit/106ce2145ae3916909f662529302060c3233df1a))
* **withdrawals:** payout webhooks only trigger a re-check; settle from the gateway GET ([#92](https://github.com/AtomiCloud/nitroso.zinc/issues/92)) ([9ed6cf0](https://github.com/AtomiCloud/nitroso.zinc/commit/9ed6cf00d9ec43883d64e332949994c283234ae8))

## [1.78.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.77.0...v1.78.0) (2026-12-17)


### ✨ Features ✨

* **withdrawals:** admin Approve pays PayNow via Airwallex transfer, with receipt ([#87](https://github.com/AtomiCloud/nitroso.zinc/issues/87)) ([5245d7b](https://github.com/AtomiCloud/nitroso.zinc/commit/5245d7b820faebe133db07cafe42001b307b3633)), closes [#84](https://github.com/AtomiCloud/nitroso.zinc/issues/84) [-#86](https://github.com/AtomiCloud/-/issues/86) [#83](https://github.com/AtomiCloud/nitroso.zinc/issues/83) [#86](https://github.com/AtomiCloud/nitroso.zinc/issues/86)

## [1.77.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.76.0...v1.77.0) (2026-12-17)


### ✨ Features ✨

* keep wallet pieces aligned with live money operations ([#86](https://github.com/AtomiCloud/nitroso.zinc/issues/86)) ([e0dd495](https://github.com/AtomiCloud/nitroso.zinc/commit/e0dd495f9a876e3c41c25d1bd59b59ce810c5ec5)), closes [#84](https://github.com/AtomiCloud/nitroso.zinc/issues/84)

## [1.76.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.75.5...v1.76.0) (2026-12-17)


### ✨ Features ✨

* add wallet pieces engine schema and ledger backfill ([#85](https://github.com/AtomiCloud/nitroso.zinc/issues/85)) ([3a1d36e](https://github.com/AtomiCloud/nitroso.zinc/commit/3a1d36e30c0622ad113e214e1c0d274cf69229c3))
* **payments:** Airwallex payment sync + admin resync of regressed payments ([#84](https://github.com/AtomiCloud/nitroso.zinc/issues/84)) ([a146575](https://github.com/AtomiCloud/nitroso.zinc/commit/a1465759bc0596107d4b325281ea64280c7f312c))

## [1.75.5](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.75.4...v1.75.5) (2026-12-17)


### 🐛 Bug Fixes 🐛

* **payments:** never regress a captured payment on out-of-order webhooks ([#83](https://github.com/AtomiCloud/nitroso.zinc/issues/83)) ([5905815](https://github.com/AtomiCloud/nitroso.zinc/commit/5905815a0eb2b0e252aa703d0a77227970ec15ff))

## [1.75.4](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.75.3...v1.75.4) (2026-12-14)


### 🐛 Bug Fixes 🐛

* **payments:** never echo the expected webhook signature ([dc4c979](https://github.com/AtomiCloud/nitroso.zinc/commit/dc4c979559ca19bc1eeb261fab203a5e0acefc35))

## [1.75.3](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.75.2...v1.75.3) (2026-12-13)


### 🐛 Bug Fixes 🐛

* **booking:** never block pre-orders on dates stored as all-excluded ([8e10e32](https://github.com/AtomiCloud/nitroso.zinc/commit/8e10e322cf90a5973b139fc833bba0b55c505c93))

## [1.75.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.75.1...v1.75.2) (2026-12-13)


### 🐛 Bug Fixes 🐛

* **booking:** reject purchases for trains that do not run ([#80](https://github.com/AtomiCloud/nitroso.zinc/issues/80)) ([7082ac5](https://github.com/AtomiCloud/nitroso.zinc/commit/7082ac571e600acf105f9771c141ae141465f6b5))

## [1.75.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.75.0...v1.75.1) (2026-12-13)


### 🐛 Bug Fixes 🐛

* **storage:** upload ticket files with their known size ([#79](https://github.com/AtomiCloud/nitroso.zinc/issues/79)) ([7dc65aa](https://github.com/AtomiCloud/nitroso.zinc/commit/7dc65aa5c642f4abdc1fa6bd00e828d904cc7669))

## [1.75.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.74.1...v1.75.0) (2026-12-01)


### ✨ Features ✨

* **users:** let users turn off booking emails ([#78](https://github.com/AtomiCloud/nitroso.zinc/issues/78)) ([3834742](https://github.com/AtomiCloud/nitroso.zinc/commit/3834742b29c23560920b66e9b54b180f4a106f17))

## [1.74.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.74.0...v1.74.1) (2026-11-13)


### 🐛 Bug Fixes 🐛

* **withdrawals:** stop parking card refunds that are healthily in flight ([#77](https://github.com/AtomiCloud/nitroso.zinc/issues/77)) ([06fe119](https://github.com/AtomiCloud/nitroso.zinc/commit/06fe119e7750c2e7322558f2e223d653fa960011))

## [1.74.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.73.0...v1.74.0) (2026-10-31)


### ✨ Features ✨

* **booking:** 2h duplicate-passport window and KTMB account check ([#75](https://github.com/AtomiCloud/nitroso.zinc/issues/75)) ([02ac814](https://github.com/AtomiCloud/nitroso.zinc/commit/02ac8140fbba6af9c116fa4da4ac5b4d7276fcd0))

## [1.73.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.72.1...v1.73.0) (2026-10-14)


### ✨ Features ✨

* **pnl:** charge monthly infrastructure on the terminal P&L ([#74](https://github.com/AtomiCloud/nitroso.zinc/issues/74)) ([345b0d7](https://github.com/AtomiCloud/nitroso.zinc/commit/345b0d72d8564202690bbb49142ed674eccec5da))

## [1.72.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.72.0...v1.72.1) (2026-10-14)


### 🐛 Bug Fixes 🐛

* **pnl:** add missing CompletedWithActual to terminated arm ([#73](https://github.com/AtomiCloud/nitroso.zinc/issues/73)) ([b67a3f4](https://github.com/AtomiCloud/nitroso.zinc/commit/b67a3f41a926c24fd1f1de70cc52a22b4c1f00fd)), closes [#65](https://github.com/AtomiCloud/nitroso.zinc/issues/65)

## [1.72.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.71.1...v1.72.0) (2026-10-10)


### ✨ Features ✨

* **invoices:** price closed months at the measured ktmb fare ([#72](https://github.com/AtomiCloud/nitroso.zinc/issues/72)) ([2b5c8b0](https://github.com/AtomiCloud/nitroso.zinc/commit/2b5c8b068c9311c08f3dc2bbbb6749ab0570c417))

## [1.71.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.71.0...v1.71.1) (2026-10-10)


### 🐛 Bug Fixes 🐛

* **booking:** read complete ktmbAmount/ktmbCurrency from the form ([#71](https://github.com/AtomiCloud/nitroso.zinc/issues/71)) ([c504c9e](https://github.com/AtomiCloud/nitroso.zinc/commit/c504c9e94d3847b6927dd214f147a3dcc9e5580f))

## [1.71.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.70.1...v1.71.0) (2026-10-10)


### ✨ Features ✨

* **invoices:** price each invoice month at that month's ktmb fare ([#70](https://github.com/AtomiCloud/nitroso.zinc/issues/70)) ([3aa31cd](https://github.com/AtomiCloud/nitroso.zinc/commit/3aa31cd3a21dadbec1a7366a43dd3618da42cb1b))

## [1.70.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.70.0...v1.70.1) (2026-10-09)


### 🐛 Bug Fixes 🐛

* **airwallex:** accept colon-less UTC offsets in Airwallex timestamps ([#69](https://github.com/AtomiCloud/nitroso.zinc/issues/69)) ([ea4d1ce](https://github.com/AtomiCloud/nitroso.zinc/commit/ea4d1ce411c33ab06c86fad8c5b0670673f8b5e1))

## [1.70.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.69.1...v1.70.0) (2026-10-09)


### ✨ Features ✨

* **withdrawals:** let an admin complete a parked withdrawal by hand ([#68](https://github.com/AtomiCloud/nitroso.zinc/issues/68)) ([84db67f](https://github.com/AtomiCloud/nitroso.zinc/commit/84db67f0dc2c98a8a1b2baf24c0220dc496093b2))

## [1.69.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.69.0...v1.69.1) (2026-10-09)


### 🐛 Bug Fixes 🐛

* **withdrawals:** plan card refunds against airwallex's refund record ([#67](https://github.com/AtomiCloud/nitroso.zinc/issues/67)) ([6830385](https://github.com/AtomiCloud/nitroso.zinc/commit/68303858c21f33e1de2bb5c09ddf7269a98173aa))

## [1.69.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.68.1...v1.69.0) (2026-09-24)


### ✨ Features ✨

* **invoices:** generate partner invoices on demand ([#66](https://github.com/AtomiCloud/nitroso.zinc/issues/66)) ([f021b9f](https://github.com/AtomiCloud/nitroso.zinc/commit/f021b9f6cb301ce2dabba1fd573bd956462de6ce))

## [1.68.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.68.0...v1.68.1) (2026-09-08)


### 🐛 Bug Fixes 🐛

* **pnl:** expose KTMB cost coverage so uncosted months are detectable ([#65](https://github.com/AtomiCloud/nitroso.zinc/issues/65)) ([fe940ef](https://github.com/AtomiCloud/nitroso.zinc/commit/fe940efe44a77a227da69490d603d324e959b912))

## [1.68.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.67.1...v1.68.0) (2026-09-08)


### ✨ Features ✨

* **withdrawals:** reconcile historic paynow card refunds ([#64](https://github.com/AtomiCloud/nitroso.zinc/issues/64)) ([910f003](https://github.com/AtomiCloud/nitroso.zinc/commit/910f0035fa749d6bcadc81252474e1a825896f28))

## [1.67.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.67.0...v1.67.1) (2026-08-05)


### 🐛 Bug Fixes 🐛

* remove argocd sync hook from api deployment ([#63](https://github.com/AtomiCloud/nitroso.zinc/issues/63)) ([3db2012](https://github.com/AtomiCloud/nitroso.zinc/commit/3db2012b694f31b2033ab0d08fd64dc34d6064d9))

## [1.67.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.66.1...v1.67.0) (2026-08-04)


### ✨ Features ✨

* **withdrawals:** export refund ARNs in the tax csv ([#62](https://github.com/AtomiCloud/nitroso.zinc/issues/62)) ([f71578d](https://github.com/AtomiCloud/nitroso.zinc/commit/f71578d3cf0b7bb59496c24bd784c1d1967259cc))

## [1.66.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.66.0...v1.66.1) (2026-07-28)


### ⚠ BREAKING CHANGES

* **withdrawals:** Administrators without the owner role can no longer access GET /api/v1.0/Withdrawal/export.

* fix(withdrawals): keep the OnlyAdmin policy under the export owner guard

Review finding: dropping the export to bare [Authorize] let every authenticated
principal — ordinary customer JWTs and tin's M2M token included — into the
action body, leaving the single in-method owner guard as the only thing between
them and the full ledger. A refactor that dropped or reordered that line would
fail open with no middleware backstop.

Restores the house pattern used by the other owner-gated endpoints
(UserController Partners and PartnerPnl): the OnlyAdmin policy narrows entry to
admins, and GuardRoleIgnoreCaseAsync(Owner) narrows that to owners. Owner is an
additional grant on top of admin, so this excludes nobody who should have it.

The test harness builds its own service collection, and the real OnlyAdmin
policy comes from configuration, so it now declares an equivalent policy or the
middleware throws before evaluating the endpoint. The authenticated fixture also
carries admin alongside the mixed-case owner claim, matching how the roles
actually arrive.

### 🐛 Bug Fixes 🐛

* **withdrawals:** restrict export to owners ([#61](https://github.com/AtomiCloud/nitroso.zinc/issues/61)) ([bfe9958](https://github.com/AtomiCloud/nitroso.zinc/commit/bfe9958419fdc053488d79ea31e49c6ff2171ce8))

## [1.66.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.65.1...v1.66.0) (2026-07-28)


### ✨ Features ✨

* **withdrawals:** export tax evidence csv ([#60](https://github.com/AtomiCloud/nitroso.zinc/issues/60)) ([f86c923](https://github.com/AtomiCloud/nitroso.zinc/commit/f86c92369e8db2ef1168162654536b14305dc495))

## [1.65.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.65.0...v1.65.1) (2026-07-22)


### 🐛 Bug Fixes 🐛

* **payments:** tolerate repeated statuses when mapping history to dictionary ([#59](https://github.com/AtomiCloud/nitroso.zinc/issues/59)) ([0958c9d](https://github.com/AtomiCloud/nitroso.zinc/commit/0958c9db5af85f5a20462cbbf9cfd3de1e1c76b6))

## [1.65.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.64.2...v1.65.0) (2026-07-19)


### ✨ Features ✨

* trim passenger name and passport on write and clean existing rows ([#58](https://github.com/AtomiCloud/nitroso.zinc/issues/58)) ([adac1bf](https://github.com/AtomiCloud/nitroso.zinc/commit/adac1bfdbe1ddc10e135a32133e8bac7885a0429))

## [1.64.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.64.1...v1.64.2) (2026-07-15)


### 🐛 Bug Fixes 🐛

* partner consumption counting, reselling signal, owner-only access ([#57](https://github.com/AtomiCloud/nitroso.zinc/issues/57)) ([4ddddeb](https://github.com/AtomiCloud/nitroso.zinc/commit/4ddddebc52b447a6375b15edf300a92b7e40018e))

## [1.64.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.64.0...v1.64.1) (2026-07-15)


### 🐛 Bug Fixes 🐛

* saturate unrepresentable SGT range bounds in P&L queries ([#56](https://github.com/AtomiCloud/nitroso.zinc/issues/56)) ([94a83b2](https://github.com/AtomiCloud/nitroso.zinc/commit/94a83b2a976a3db5538ff98f9571f36d45faa855))

## [1.64.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.63.0...v1.64.0) (2026-07-15)


### ✨ Features ✨

* PDPA account wipe — erase PII, retain financial records ([#55](https://github.com/AtomiCloud/nitroso.zinc/issues/55)) ([745b050](https://github.com/AtomiCloud/nitroso.zinc/commit/745b050797404098adc1962dcd8cb508479dfbf8))

## [1.63.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.62.0...v1.63.0) (2026-07-15)


### ✨ Features ✨

* partner boost counts, account-fee capture, owner-gated history ([#54](https://github.com/AtomiCloud/nitroso.zinc/issues/54)) ([946da67](https://github.com/AtomiCloud/nitroso.zinc/commit/946da679cfe3021ee6ac0ce61d65f5d5c89e7799))

## [1.62.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.61.1...v1.62.0) (2026-07-15)


### ✨ Features ✨

* terminal-event P&L engine ([#53](https://github.com/AtomiCloud/nitroso.zinc/issues/53)) ([e474d3e](https://github.com/AtomiCloud/nitroso.zinc/commit/e474d3e3b6f77f155c051c88531b7dff0472935b))

## [1.61.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.61.0...v1.61.1) (2026-07-15)


### 🐛 Bug Fixes 🐛

* allow recording KTMB actual cost on terminated bookings ([#52](https://github.com/AtomiCloud/nitroso.zinc/issues/52)) ([50d8966](https://github.com/AtomiCloud/nitroso.zinc/commit/50d8966955da62f7fd3f80c79936c72ed00b94a5))

## [1.61.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.60.0...v1.61.0) (2026-07-15)


### ✨ Features ✨

* capture KTMB termination refunds ([#51](https://github.com/AtomiCloud/nitroso.zinc/issues/51)) ([0644cf9](https://github.com/AtomiCloud/nitroso.zinc/commit/0644cf969e3a849dbefc88dc31740b8e906b31a9)), closes [nitroso.tin#46](https://github.com/AtomiCloud/nitroso.tin/issues/46)

## [1.60.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.59.1...v1.60.0) (2026-07-15)


### ✨ Features ✨

* partner listing + per-user P&L ([#50](https://github.com/AtomiCloud/nitroso.zinc/issues/50)) ([614acf8](https://github.com/AtomiCloud/nitroso.zinc/commit/614acf886b490704f6eaf1486b233e45b5439143))

## [1.59.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.59.0...v1.59.1) (2026-07-14)


### 🐛 Bug Fixes 🐛

* sync payment gateway fees by attempt id + hourly auto-sync ([#49](https://github.com/AtomiCloud/nitroso.zinc/issues/49)) ([fe6b340](https://github.com/AtomiCloud/nitroso.zinc/commit/fe6b340f65640816906a02088a3a73400cb1e6da))

## [1.59.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.58.0...v1.59.0) (2026-07-14)


### ✨ Features ✨

* monthly P&L analysis endpoint ([#48](https://github.com/AtomiCloud/nitroso.zinc/issues/48)) ([bc8cf39](https://github.com/AtomiCloud/nitroso.zinc/commit/bc8cf39151f08bb4412a7277e48f06b5ab5239bd))

## [1.58.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.57.0...v1.58.0) (2026-07-14)


### ✨ Features ✨

* per-travel-day 6h-block profit analysis ([#47](https://github.com/AtomiCloud/nitroso.zinc/issues/47)) ([683384c](https://github.com/AtomiCloud/nitroso.zinc/commit/683384c8700107d50a81f9481e97c648a579750d))

## [1.57.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.56.0...v1.57.0) (2026-07-14)


### ✨ Features ✨

* **booking:** travel-date quarter-day demand analysis ([#46](https://github.com/AtomiCloud/nitroso.zinc/issues/46)) ([5caad60](https://github.com/AtomiCloud/nitroso.zinc/commit/5caad60a5d1c9843649bca378529109a7033cf6d))

## [1.56.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.55.1...v1.56.0) (2026-07-14)


### ✨ Features ✨

* **booking:** actual KTMB cost capture, backfill and MYR-SGD fx rates ([#45](https://github.com/AtomiCloud/nitroso.zinc/issues/45)) ([fa1020b](https://github.com/AtomiCloud/nitroso.zinc/commit/fa1020bf6115951e23d46e30a30c7faed64dc124))

## [1.55.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.55.0...v1.55.1) (2026-07-14)


### 🐛 Bug Fixes 🐛

* **booking:** slot-aware priority eligibility for the purchase page ([#44](https://github.com/AtomiCloud/nitroso.zinc/issues/44)) ([26ea1a3](https://github.com/AtomiCloud/nitroso.zinc/commit/26ea1a3f463a8e1375033cd976c59fc2b959941a))

## [1.55.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.54.0...v1.55.0) (2026-07-13)


### ✨ Features ✨

* **booking:** unify priority queue into one policy chain ([#43](https://github.com/AtomiCloud/nitroso.zinc/issues/43)) ([e1311aa](https://github.com/AtomiCloud/nitroso.zinc/commit/e1311aabd937e75359b15b8ec971428998629466))

## [1.54.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.53.0...v1.54.0) (2026-07-13)


### ✨ Features ✨

* **booking:** priority policies and per-timeslot slot cap ([#42](https://github.com/AtomiCloud/nitroso.zinc/issues/42)) ([ad91adc](https://github.com/AtomiCloud/nitroso.zinc/commit/ad91adc269b5d6e5c51df9146e180ae76602ab91))

## [1.53.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.52.0...v1.53.0) (2026-07-13)


### ✨ Features ✨

* **booking:** expose priority/normal split in queue position ([#41](https://github.com/AtomiCloud/nitroso.zinc/issues/41)) ([4f0f3f3](https://github.com/AtomiCloud/nitroso.zinc/commit/4f0f3f365e2c750da589861ac671ea84ca542bc4))

## [1.52.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.51.0...v1.52.0) (2026-07-13)


### ✨ Features ✨

* **booking:** order priority group by boost time ([#40](https://github.com/AtomiCloud/nitroso.zinc/issues/40)) ([21d5a69](https://github.com/AtomiCloud/nitroso.zinc/commit/21d5a69db9c3aa7f6f98f3754c2ae8fa4e0f34d7))

## [1.51.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.50.0...v1.51.0) (2026-07-12)


### ✨ Features ✨

* **analysis:** airwallex fee capture, ktmb costs, priority queue split ([#39](https://github.com/AtomiCloud/nitroso.zinc/issues/39)) ([71736b8](https://github.com/AtomiCloud/nitroso.zinc/commit/71736b83617260be2bc235f8cf1015759578ea73))

## [1.50.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.49.0...v1.50.0) (2026-07-12)


### ✨ Features ✨

* **withdrawal:** configurable method policy and sweep switch ([#38](https://github.com/AtomiCloud/nitroso.zinc/issues/38)) ([9a73871](https://github.com/AtomiCloud/nitroso.zinc/commit/9a73871fcafd0a5440260b397912928afa564b6a))

## [1.49.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.48.0...v1.49.0) (2026-07-12)


### ✨ Features ✨

* **analysis:** sales analysis endpoints and priority boost targeting ([#37](https://github.com/AtomiCloud/nitroso.zinc/issues/37)) ([f72d779](https://github.com/AtomiCloud/nitroso.zinc/commit/f72d779ee353970d5b227d67d706dc74ce583967))

## [1.48.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.47.0...v1.48.0) (2026-07-11)


### ✨ Features ✨

* **withdrawal:** card-refund rail with fragmented oldest-first refunds ([#36](https://github.com/AtomiCloud/nitroso.zinc/issues/36)) ([4fdce5e](https://github.com/AtomiCloud/nitroso.zinc/commit/4fdce5e62328b8daa2cf38c27a5ecd1bb749e843))

## [1.47.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.46.2...v1.47.0) (2026-07-10)


### ✨ Features ✨

* **booking:** recovery retries and ticket repair ([#35](https://github.com/AtomiCloud/nitroso.zinc/issues/35)) ([44a86f5](https://github.com/AtomiCloud/nitroso.zinc/commit/44a86f5456831d658e8b76d6f7d131bce3278d2d))

## [1.46.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.46.1...v1.46.2) (2026-07-10)


### 🐛 Bug Fixes 🐛

* **booking:** enforce Singapore cutoff and harden stats ([#34](https://github.com/AtomiCloud/nitroso.zinc/issues/34)) ([0b8cf2d](https://github.com/AtomiCloud/nitroso.zinc/commit/0b8cf2da3d992aab1db444ea4d977101d5fb675f))

## [1.46.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.46.0...v1.46.1) (2026-07-10)


### 🐛 Bug Fixes 🐛

* **pricing:** correct lead-time targeting ([#33](https://github.com/AtomiCloud/nitroso.zinc/issues/33)) ([c65cf39](https://github.com/AtomiCloud/nitroso.zinc/commit/c65cf39494aad4695ec2bb9ad8452d0924d58faf))

## [1.46.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.45.0...v1.46.0) (2026-07-10)


### ✨ Features ✨

* **stats:** stats v2 via materialized view, new dims, milestones ([#32](https://github.com/AtomiCloud/nitroso.zinc/issues/32)) ([eff52f5](https://github.com/AtomiCloud/nitroso.zinc/commit/eff52f5be9cbe3a0868130db158206ae5e29d90e))

## [1.45.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.44.0...v1.45.0) (2026-07-09)


### ✨ Features ✨

* **pricing:** per-slot pricing, discount targeting, extra roles, termination fee ([#31](https://github.com/AtomiCloud/nitroso.zinc/issues/31)) ([31e859e](https://github.com/AtomiCloud/nitroso.zinc/commit/31e859e3cd37d22969a84c3bc85c67bd2b624a0c))

## [1.44.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.43.1...v1.44.0) (2026-07-09)


### ✨ Features ✨

* **cost:** policy engine and priority queue ([#30](https://github.com/AtomiCloud/nitroso.zinc/issues/30)) ([794860f](https://github.com/AtomiCloud/nitroso.zinc/commit/794860fd130613bdfa90015061cb7eeed7b94acc))

## [1.43.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.43.0...v1.43.1) (2026-07-09)


### 🐛 Bug Fixes 🐛

* **storage:** verify object persisted after upload before returning its key ([#28](https://github.com/AtomiCloud/nitroso.zinc/issues/28)) ([520b2df](https://github.com/AtomiCloud/nitroso.zinc/commit/520b2dfb97198d921194e112f7bc16fec3ecc800))

## [1.43.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.42.0...v1.43.0) (2026-07-09)


### ✨ Features ✨

* **bookings:** queue position, search totals, stats, fuzzy name, SGT emails ([#29](https://github.com/AtomiCloud/nitroso.zinc/issues/29)) ([3e382ab](https://github.com/AtomiCloud/nitroso.zinc/commit/3e382ab363096bbdbe5f1f4805f160b324bdbea7))

## [1.42.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.41.0...v1.42.0) (2026-07-09)


### ✨ Features ✨

* **fees:** fee queue with flat+percentage for withdrawal and deposit ([#27](https://github.com/AtomiCloud/nitroso.zinc/issues/27)) ([f1312c3](https://github.com/AtomiCloud/nitroso.zinc/commit/f1312c32650becb846700860dcc96033a6900b2b))

## [1.41.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.40.0...v1.41.0) (2026-07-09)


### ✨ Features ✨

* **withdrawal:** admin-editable fee rate stored in the database ([39cfc42](https://github.com/AtomiCloud/nitroso.zinc/commit/39cfc428c9a586078476360b017a07273fe16c17))
* **withdrawal:** schedulable fee changes via effective date ([8bc73e5](https://github.com/AtomiCloud/nitroso.zinc/commit/8bc73e530cb581348df37e78b2be7196435f30b5))


### 🐛 Bug Fixes 🐛

* **withdrawal:** no zero-fee ledger row, reject past effective dates ([1a2b0f2](https://github.com/AtomiCloud/nitroso.zinc/commit/1a2b0f23a46951f184d94c93ed1222ab3703886d))

## [1.40.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.39.0...v1.40.0) (2026-07-08)


### ✨ Features ✨

* **passenger:** expose owner user id on passenger responses ([90eacd0](https://github.com/AtomiCloud/nitroso.zinc/commit/90eacd09d12b7d71b92bea65bc124e8c383c2085))
* **booking:** sort by purchase and fulfilment instants ([90a57fb](https://github.com/AtomiCloud/nitroso.zinc/commit/90a57fbfa653561b4800ac0b07fb02a09c27b3e2))

## [1.39.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.38.0...v1.39.0) (2026-07-08)


### ✨ Features ✨

* **withdrawal:** gateway reconciliation and RequireManualIntervention ([8ec0032](https://github.com/AtomiCloud/nitroso.zinc/commit/8ec003259bbb38fa76d96702a2c5e26593bb6f85))

## [1.38.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.37.0...v1.38.0) (2026-07-08)


### ✨ Features ✨

* **withdrawal:** 4 percent fee and automated Airwallex PayNow payout ([dcd6be5](https://github.com/AtomiCloud/nitroso.zinc/commit/dcd6be56f2dd33103c085bf9be9ed4ecf7332b31))
* **booking:** expose owner user id on booking responses ([b6a161c](https://github.com/AtomiCloud/nitroso.zinc/commit/b6a161ce624cf203ec1201c30afe39b5f878129d))
* **booking:** stamp LastBuyingAt and guard revert with force flag ([8ae4d3e](https://github.com/AtomiCloud/nitroso.zinc/commit/8ae4d3e2c541974d2d20ba00f43b28e25f291407))
* **announcement:** withdrawal fee email with admin endpoints ([cb5cfd0](https://github.com/AtomiCloud/nitroso.zinc/commit/cb5cfd0d5e8cd42721d41e33422d135fca68e381))


### 🐛 Bug Fixes 🐛

* **withdrawal:** guard phase 3 against concurrent transitions ([5539868](https://github.com/AtomiCloud/nitroso.zinc/commit/5539868ecb51d724fec899d9fe8ff171b0f89d09))
* **withdrawal:** map operation errors to 4xx, add escape hatches ([e90c5c8](https://github.com/AtomiCloud/nitroso.zinc/commit/e90c5c80d578f4c581a9e538c55e46a7aa3b8b44))
* **withdrawal:** no double payout on ambiguous gateway failure ([8103fd0](https://github.com/AtomiCloud/nitroso.zinc/commit/8103fd00b1c45102c16756ce0d8f17b89f95ad3b))
* **withdrawal:** review feedback on audit trail, PII and validation ([2c3b4b0](https://github.com/AtomiCloud/nitroso.zinc/commit/2c3b4b0ac6625ba2fa93bbc43e1de0d18f4a3c57))
* **booking:** stable pagination order and dead-constant cleanup ([3a50cf6](https://github.com/AtomiCloud/nitroso.zinc/commit/3a50cf62f4287d7f439d5fec621584f7cfc4fdc7))

## [1.37.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.36.0...v1.37.0) (2026-07-05)


### ✨ Features ✨

* **booking:** admin resolution actions for RequireManualIntervention ([602b48d](https://github.com/AtomiCloud/nitroso.zinc/commit/602b48dfa41dc317a2941dbc62393258d601e7e4))

## [1.36.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.35.0...v1.36.0) (2026-07-05)


### ✨ Features ✨

* **booking:** atomic Buying->Pending revert + allow tin to GET booking ([d7de5f5](https://github.com/AtomiCloud/nitroso.zinc/commit/d7de5f59daf97cc754ac050e999c86350e6d2ebc))

## [1.35.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.34.0...v1.35.0) (2026-07-04)


### ✨ Features ✨

* **booking:** dedicated Duplicate + ManualIntervention customer emails ([ce6db5b](https://github.com/AtomiCloud/nitroso.zinc/commit/ce6db5bd613bb5cdfdb91d2408a472f5201bdfa8))

## [1.34.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.33.2...v1.34.0) (2026-07-03)


### ✨ Features ✨

* **booking:** duplicate-passport recovery states, remove unguarded revert ([3dc03f3](https://github.com/AtomiCloud/nitroso.zinc/commit/3dc03f3a620fd7bf38c6bbb58afd5008a96be307))


### 🐛 Bug Fixes 🐛

* **booking:** guard Complete and Duplicate against double money moves ([e09c936](https://github.com/AtomiCloud/nitroso.zinc/commit/e09c936a1c86b8c4e2893999cdec6213f396ee48))
* **booking:** guard the Buying transition against stale status writes ([751e543](https://github.com/AtomiCloud/nitroso.zinc/commit/751e543a9116506de954c90c8f5f1b862e67b100))
* **booking:** run status-only recovery transitions inside a transaction ([be01103](https://github.com/AtomiCloud/nitroso.zinc/commit/be01103ea8f4b4e14e9a0938e9729466dfab1b1c))

## [1.33.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.33.1...v1.33.2) (2025-10-05)


### 🐛 Bug Fixes 🐛

* bitnami legacy problem ([4d1baad](https://github.com/AtomiCloud/nitroso.zinc/commit/4d1baad0fbf3c4f6eb4d2ee300c1703c47030e2d))
* ci ([4025300](https://github.com/AtomiCloud/nitroso.zinc/commit/4025300ac3fd7f9b588662033cdc88be402d3ce9))
* missing nix setup ([85f72a9](https://github.com/AtomiCloud/nitroso.zinc/commit/85f72a9af98f40f8b55742653c55f8924867242a))

## [1.33.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.33.0...v1.33.1) (2025-08-22)


### 🐛 Bug Fixes 🐛

* incorrect booking links ([9e10d51](https://github.com/AtomiCloud/nitroso.zinc/commit/9e10d51ca2a6069823a9c3d02cc04084749b4676))

## [1.33.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.32.1...v1.33.0) (2025-08-17)


### ✨ Features ✨

* reduce the timeout to 5 seconds ([b47ece8](https://github.com/AtomiCloud/nitroso.zinc/commit/b47ece85958d7952294a997b7e8a2bd8e8df4a7d))

## [1.32.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.32.0...v1.32.1) (2025-08-17)


### 🐛 Bug Fixes 🐛

* use SES to send out emails ([32ddfff](https://github.com/AtomiCloud/nitroso.zinc/commit/32ddfffd8de229b320d4c869a34d71e56d20e7bd))

## [1.32.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.31.0...v1.32.0) (2025-08-17)


### ✨ Features ✨

* log smtp config on failure ([f284134](https://github.com/AtomiCloud/nitroso.zinc/commit/f284134eaeefda8325833a1a2aeb4a8f8cd1bb44))

## [1.31.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.30.1...v1.31.0) (2025-08-17)


### ✨ Features ✨

* missing exception in logs ([7c0acba](https://github.com/AtomiCloud/nitroso.zinc/commit/7c0acbaf87f1b155266564c955830877ef4d429a))

## [1.30.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.30.0...v1.30.1) (2025-08-17)


### 🐛 Bug Fixes 🐛

* incorrect production value ([23fd8c9](https://github.com/AtomiCloud/nitroso.zinc/commit/23fd8c931eaf3c2360a059e05130a66c587c5ca5))

## [1.30.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.29.0...v1.30.0) (2025-08-10)


### 📜 Documentation 📜

* smtpclientfactory ambiguity ([3990fab](https://github.com/AtomiCloud/nitroso.zinc/commit/3990fab14a821474dfdb2a886521830114b484f3))


### ✨ Features ✨

* allow events to send email ([8a1d0e0](https://github.com/AtomiCloud/nitroso.zinc/commit/8a1d0e05090d8dfe62c83f2defbb99638d06cc09))
* thread-safe cache ([c2cbdae](https://github.com/AtomiCloud/nitroso.zinc/commit/c2cbdae7644f02704527477b13e2c37020109ff4))


### 🐛 Bug Fixes 🐛

* add cancellation tokent to smtp client ([cb4eba3](https://github.com/AtomiCloud/nitroso.zinc/commit/cb4eba370e91e4fe76f73af1161bf7ef118b7b92))
* className placed inside style object – invalid JSX ([4806e09](https://github.com/AtomiCloud/nitroso.zinc/commit/4806e09601b3923cbba50d94670b78a5954fe9e5))
* incorrect baseUrl injection ([94d6a3d](https://github.com/AtomiCloud/nitroso.zinc/commit/94d6a3db56e43ac77fad6ba4cc25e05ad4218e0c))
* strip trailing slashes for pichu & pikachu baseUrl ([18204d4](https://github.com/AtomiCloud/nitroso.zinc/commit/18204d4f46a7b7dbea1fd9203cd453fc6feca026))

## [1.29.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.28.4...v1.29.0) (2025-08-03)


### ✨ Features ✨

* sync email, email verified, roles ([bea47ef](https://github.com/AtomiCloud/nitroso.zinc/commit/bea47efa4ce6118d889fd3f09d5212ef9768af42))


### 🐛 Bug Fixes 🐛

* incorrect release pins ([df81a32](https://github.com/AtomiCloud/nitroso.zinc/commit/df81a32826fb0c9b901956548773396aaa4b0813))
* prettier formatting ([be77dbb](https://github.com/AtomiCloud/nitroso.zinc/commit/be77dbb9cac1257d0266ec9e040134fcccf68296))

## [1.28.4](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.28.3...v1.28.4) (2024-08-12)


### 🐛 Bug Fixes 🐛

* move termination to use stream redis ([3dcdea8](https://github.com/AtomiCloud/nitroso.zinc/commit/3dcdea8be2e7ac4b4b791c1117e524deabd902b7))

## [1.28.3](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.28.2...v1.28.3) (2024-08-11)


### 🐛 Bug Fixes 🐛

* incorrect client ID in nitroso ([db90b8f](https://github.com/AtomiCloud/nitroso.zinc/commit/db90b8f836da0d8ff3d02e3bf8ccd1c9ef5c8b41))

## [1.28.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.28.1...v1.28.2) (2024-08-11)


### 🐛 Bug Fixes 🐛

* **revert:** non-all search ([bf2d7eb](https://github.com/AtomiCloud/nitroso.zinc/commit/bf2d7eb5b4adc53656f1aa0fdc9f361be2e20133))

## [1.28.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.28.0...v1.28.1) (2024-08-11)


### 🐛 Bug Fixes 🐛

* use manual key references ([551aabc](https://github.com/AtomiCloud/nitroso.zinc/commit/551aabcf66a0cb4dc37d4147f4499ba7e6f2032a))

## [1.28.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.27.0...v1.28.0) (2024-08-11)


### ✨ Features ✨

* migrate to infisical ([048b5b4](https://github.com/AtomiCloud/nitroso.zinc/commit/048b5b4a2ce81830e9dee95b37b1918e6e9e4459))


### 🐛 Bug Fixes 🐛

* configuration and helm lock ([9b289fa](https://github.com/AtomiCloud/nitroso.zinc/commit/9b289faaa6dbf92dd3f6af92a0466ba9fda70d08))
* merge ([562e21b](https://github.com/AtomiCloud/nitroso.zinc/commit/562e21b846cf9e1e20bb77cbe963c24659396b17))

## [1.27.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.26.0...v1.27.0) (2024-07-13)


### ✨ Features ✨

* disable CDC to capture buying state ([dc203bd](https://github.com/AtomiCloud/nitroso.zinc/commit/dc203bd6fb723e8687378319c5bd81272d975cc4))

## [1.26.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.25.4...v1.26.0) (2024-07-13)


### ✨ Features ✨

* allow tin to receive to search ([3b77a5d](https://github.com/AtomiCloud/nitroso.zinc/commit/3b77a5d0d439963ee8b638e0f5b6a7587b1d5f26))

## [1.25.4](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.25.3...v1.25.4) (2024-07-13)


### 🐛 Bug Fixes 🐛

* migrate back to local redis ([2868cab](https://github.com/AtomiCloud/nitroso.zinc/commit/2868cab610d5075afd54fe1fd0e5da9e050b0811))

## [1.25.3](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.25.2...v1.25.3) (2024-07-13)


### 🐛 Bug Fixes 🐛

* missing validators in passenger and bookings ([c2f83d2](https://github.com/AtomiCloud/nitroso.zinc/commit/c2f83d219c4337e5bd15b8765610101903eda926))

## [1.25.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.25.1...v1.25.2) (2024-07-13)


### 🐛 Bug Fixes 🐛

* bump ([10230ad](https://github.com/AtomiCloud/nitroso.zinc/commit/10230addd231ee76125eec0667993b315287115e))

## [1.25.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.25.0...v1.25.1) (2024-07-13)


### 🐛 Bug Fixes 🐛

* incorrect regex validation for passenger for fullname ([e98723c](https://github.com/AtomiCloud/nitroso.zinc/commit/e98723cbdc9e086e8204f4a037fd7848813bb97c))

## [1.25.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.24.0...v1.25.0) (2024-07-13)


### ✨ Features ✨

* revert buying status ([dd63aee](https://github.com/AtomiCloud/nitroso.zinc/commit/dd63aeeaad017114b3eee286e20b3becd4c4f203))


### 🐛 Bug Fixes 🐛

* incorrect validation for passport ([3081ce7](https://github.com/AtomiCloud/nitroso.zinc/commit/3081ce74ee4fc5bad8ac32d7ebc6ab04fa367507))


### 🔼 Dependency Upstreams 🔼

* update sg to 0.9.0 ([1d3b8ce](https://github.com/AtomiCloud/nitroso.zinc/commit/1d3b8ce5545cf5c7be7fef45ed08d2510b2d34b4))

## [1.24.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.23.0...v1.24.0) (2024-03-07)


### ✨ Features ✨

* configuration termination timing ([4b3c258](https://github.com/AtomiCloud/nitroso.zinc/commit/4b3c258003dedb333e57775fc0d8e8397a55a1db))

## [1.23.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.22.3...v1.23.0) (2024-03-07)


### ✨ Features ✨

* look forward 2 hours to check which tickets should be refunded ([61050d9](https://github.com/AtomiCloud/nitroso.zinc/commit/61050d9da75d4f8221ba188ed986ff142794b945))

## [1.22.3](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.22.2...v1.22.3) (2024-03-05)


### 🐛 Bug Fixes 🐛

* passenger name validation incorrect ([2e12d86](https://github.com/AtomiCloud/nitroso.zinc/commit/2e12d86a82be489960bd1716447fb6803d1c2085))

## [1.22.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.22.1...v1.22.2) (2024-03-05)


### 🐛 Bug Fixes 🐛

* regex for passenger full name ([ef0c62b](https://github.com/AtomiCloud/nitroso.zinc/commit/ef0c62b449249e35e54e202125c365f177810b0e))

## [1.22.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.22.0...v1.22.1) (2024-03-02)


### 🐛 Bug Fixes 🐛

* remove nullable ([470576f](https://github.com/AtomiCloud/nitroso.zinc/commit/470576f2c0da8b176c1472dd5d493d6b8af5ef43))
* withdrawal cannot be rejected ([239ffc0](https://github.com/AtomiCloud/nitroso.zinc/commit/239ffc01ade95e576b463b2646f7891ba675b6f1))

## [1.22.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.21.3...v1.22.0) (2024-03-01)


### ✨ Features ✨

* order by latst date ([60505cd](https://github.com/AtomiCloud/nitroso.zinc/commit/60505cdf43fb14a1b30cecbf56f4e38cc697536f))

## [1.21.3](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.21.2...v1.21.3) (2024-03-01)


### 🐛 Bug Fixes 🐛

* delay transaction problem ([0bcbdbd](https://github.com/AtomiCloud/nitroso.zinc/commit/0bcbdbd2864e4463da0b688fd8548a741793920d))

## [1.21.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.21.1...v1.21.2) (2024-03-01)


### 🐛 Bug Fixes 🐛

* missing config for QueueName ([367ae40](https://github.com/AtomiCloud/nitroso.zinc/commit/367ae40bf1b1e48928ed47751c769b3462458ffe))

## [1.21.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.21.0...v1.21.1) (2024-03-01)


### 🐛 Bug Fixes 🐛

* transaciton error in callbacks ([03c08fd](https://github.com/AtomiCloud/nitroso.zinc/commit/03c08fd17a530dcfcc211e5a13b1ec69c8e02014))

## [1.21.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.20.2...v1.21.0) (2024-03-01)


### ✨ Features ✨

* write to to terminator queue when terminate ([5fee1fc](https://github.com/AtomiCloud/nitroso.zinc/commit/5fee1fc8239aefbd6d666b6d744104d922efbafe))

## [1.20.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.20.1...v1.20.2) (2024-03-01)


### 🐛 Bug Fixes 🐛

* incorrect payment update due to not updating wallet ([dca4011](https://github.com/AtomiCloud/nitroso.zinc/commit/dca40118d32824e93a50cc375780a8a715f75de1))

## [1.20.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.20.0...v1.20.1) (2024-03-01)


### 🐛 Bug Fixes 🐛

* prevent termination after 30min before tickets ([80958d9](https://github.com/AtomiCloud/nitroso.zinc/commit/80958d9e482d82f65c1ef9b4ebc24d8adc8dec37))

## [1.20.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.19.1...v1.20.0) (2024-03-01)


### ✨ Features ✨

* airwallex webhook acceptor ([2247635](https://github.com/AtomiCloud/nitroso.zinc/commit/2247635aab796e604aec870fd29d035c88a6e906))
* initial payment design ([d3c1143](https://github.com/AtomiCloud/nitroso.zinc/commit/d3c1143c1b78f9adff0f359e53cbc017588117c5))

## [1.19.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.19.0...v1.19.1) (2024-02-29)


### 🐛 Bug Fixes 🐛

* Scope under App.Error.V1 doesn't have parameterless constructors ([743fbb2](https://github.com/AtomiCloud/nitroso.zinc/commit/743fbb2c5748c183dadc66b87b1a03f9bb18e7da))

## [1.19.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.18.0...v1.19.0) (2024-02-28)


### ✨ Features ✨

* endpoint to list bookings to refund ([7a18866](https://github.com/AtomiCloud/nitroso.zinc/commit/7a1886678ab581534003259c5c6827c05e83cedf))

## [1.18.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.17.2...v1.18.0) (2024-02-28)


### ✨ Features ✨

* store booking number and ticket number ([1184bfd](https://github.com/AtomiCloud/nitroso.zinc/commit/1184bfd7eb8ae78d3da533da665cdc63e54ac0a7))

## [1.17.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.17.1...v1.17.2) (2024-02-25)


### 🐛 Bug Fixes 🐛

* allow release to not depend on helm publish ([aa6c3dc](https://github.com/AtomiCloud/nitroso.zinc/commit/aa6c3dcdc0f1143a0f85f6529d960e25dd289a77))

## [1.17.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.17.0...v1.17.1) (2024-02-25)


### 🐛 Bug Fixes 🐛

* test CI ([5cd0be6](https://github.com/AtomiCloud/nitroso.zinc/commit/5cd0be6cece2822bec54b4401018bca6f2c35c52))

## [1.17.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.16.0...v1.17.0) (2024-02-24)


### ✨ Features ✨

* migrate to new actions ([58db85c](https://github.com/AtomiCloud/nitroso.zinc/commit/58db85c548d689f42fbb19f434f50a3ddf066064))


### 🐛 Bug Fixes 🐛

* incorrect docker action ([e949cb6](https://github.com/AtomiCloud/nitroso.zinc/commit/e949cb6874e7ec0fdb85944870f515ea255a1187))
* incorrect docker action ([dc3d357](https://github.com/AtomiCloud/nitroso.zinc/commit/dc3d35749d9d5323853613c2a052e64a788b5d8e))
* missing github action branch in docker build step ([8383da2](https://github.com/AtomiCloud/nitroso.zinc/commit/8383da2dce7b250f599e1e639d067779416db035))

## [1.16.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.15.0...v1.16.0) (2024-01-25)


### ✨ Features ✨

* allowing update as admin ([2d72974](https://github.com/AtomiCloud/nitroso.zinc/commit/2d729743acd0e942287071acdb989cfd073aeffa))

## [1.15.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.14.3...v1.15.0) (2024-01-21)


### ✨ Features ✨

* allow frontend to query counts ([e1a30c0](https://github.com/AtomiCloud/nitroso.zinc/commit/e1a30c0f827c763416e9f9d2f4fe02e802097655))
* cost and discounts ([3b58f41](https://github.com/AtomiCloud/nitroso.zinc/commit/3b58f41e65fdd4d4cb61594690676c5c7cef7af4))

## [1.14.3](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.14.2...v1.14.3) (2024-01-18)


### 🐛 Bug Fixes 🐛

* required for non-nullable by default ([e835bc2](https://github.com/AtomiCloud/nitroso.zinc/commit/e835bc24007238b2c1977957aa36ae453eda1873))

## [1.14.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.14.1...v1.14.2) (2024-01-18)


### 🐛 Bug Fixes 🐛

* incorrect cancel withdrawal request transaction ([08dbce3](https://github.com/AtomiCloud/nitroso.zinc/commit/08dbce394dd61a1dc5e987bd88247bbf6f5f2dad))

## [1.14.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.14.0...v1.14.1) (2024-01-18)


### 🐛 Bug Fixes 🐛

* incorrect transaction type ([6ba0acc](https://github.com/AtomiCloud/nitroso.zinc/commit/6ba0acc368153efc19096e47b3f4cfa1951977be))
* order withdrawal ([98b308f](https://github.com/AtomiCloud/nitroso.zinc/commit/98b308f134448577b73b21ac763a3e54a7f4f400))
* transaction orderby createdAt ([5db7fed](https://github.com/AtomiCloud/nitroso.zinc/commit/5db7fed5a8e19e4d5378d19b3ff35925a2105f20))

## [1.14.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.13.0...v1.14.0) (2024-01-14)


### ✨ Features ✨

* provider user ID in wallet ([52abd9b](https://github.com/AtomiCloud/nitroso.zinc/commit/52abd9b5a0eb6bb39ec15d69bf280fd868f59caf))

## [1.13.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.12.1...v1.13.0) (2024-01-14)


### ✨ Features ✨

* allow admin to access wallet ([ac3b240](https://github.com/AtomiCloud/nitroso.zinc/commit/ac3b24008d106814ec79d5c20a1c59d0724cbab1))


### 🐛 Bug Fixes 🐛

* allow admins to access user table ([3aab6c9](https://github.com/AtomiCloud/nitroso.zinc/commit/3aab6c9a5d80bd93635ed0387c12eeb6b07f1628))

## [1.12.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.12.0...v1.12.1) (2024-01-13)


### 🐛 Bug Fixes 🐛

* better auth resp for policy ([604128d](https://github.com/AtomiCloud/nitroso.zinc/commit/604128d22a075bf99064a9fcf0f2760315f934c4))

## [1.12.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.11.0...v1.12.0) (2024-01-13)


### ✨ Features ✨

* improve auth error handling ([89c07ee](https://github.com/AtomiCloud/nitroso.zinc/commit/89c07eef96e69ed51fcac21cbde025156e914b5a))

## [1.11.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.10.0...v1.11.0) (2024-01-12)


### ✨ Features ✨

* withdrawal ([434c7f6](https://github.com/AtomiCloud/nitroso.zinc/commit/434c7f62f6a672d5e9254f90da9918efd8bd240e))

## [1.10.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.9.0...v1.10.0) (2024-01-07)


### ✨ Features ✨

* allow admin to topup wallet ([8cf8e66](https://github.com/AtomiCloud/nitroso.zinc/commit/8cf8e6630b2f214426a1afa966babb2517fa3d94))
* allow cost calcualtor to take in roles ([c12225d](https://github.com/AtomiCloud/nitroso.zinc/commit/c12225dbdfa78baf5d156469124050339f59f88d))

## [1.9.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.8.8...v1.9.0) (2024-01-07)


### ✨ Features ✨

* wallet and transaction API ([230f980](https://github.com/AtomiCloud/nitroso.zinc/commit/230f980b8c1c81e9c56126fa9d1d8ee82c664825))

## [1.8.8](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.8.7...v1.8.8) (2024-01-02)


### 🐛 Bug Fixes 🐛

* incorrect service name for master redis ([7c1f9ec](https://github.com/AtomiCloud/nitroso.zinc/commit/7c1f9ec99d5fdfa041827845b32cea28d142a89c))
* no update for helm lock ([fce40c5](https://github.com/AtomiCloud/nitroso.zinc/commit/fce40c5e4bd37124bf016119ba319c017b943881))
* use real redis for streams ([7eaf117](https://github.com/AtomiCloud/nitroso.zinc/commit/7eaf117c289fe5436eabbf52658e4cbf3b43e73e))

## [1.8.7](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.8.6...v1.8.7) (2023-12-27)


### 🐛 Bug Fixes 🐛

* change health check interval to 30s ([10fc265](https://github.com/AtomiCloud/nitroso.zinc/commit/10fc2651f60aea1b740a913c5399a3bb4b067198))

## [1.8.6](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.8.5...v1.8.6) (2023-12-27)


### 🐛 Bug Fixes 🐛

* missing sync hook ([33c4283](https://github.com/AtomiCloud/nitroso.zinc/commit/33c4283d903e91e03c638078b9fc354362757164))

## [1.8.5](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.8.4...v1.8.5) (2023-12-27)


### 🐛 Bug Fixes 🐛

* migration job not re-creating ([7f5773d](https://github.com/AtomiCloud/nitroso.zinc/commit/7f5773de563ebd67866c2eb57582f7deb55ac936))

## [1.8.4](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.8.3...v1.8.4) (2023-12-27)


### 🐛 Bug Fixes 🐛

* drop_log annotation to disable double logging ([9cb036f](https://github.com/AtomiCloud/nitroso.zinc/commit/9cb036f55a1b3a99b9e784e545b52de8c45fbd01))

## [1.8.3](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.8.2...v1.8.3) (2023-12-27)


### 🐛 Bug Fixes 🐛

* conflicting root secret name ([ae744f0](https://github.com/AtomiCloud/nitroso.zinc/commit/ae744f07fe144af7eba967973b96c4a8ca6cca3a))
* missing secret ([8f92ede](https://github.com/AtomiCloud/nitroso.zinc/commit/8f92ede6ccae0a3bcfe755563fbf2d7626cf6ae7))
* unpin tzdata and cacerts for alpine docker images ([35b0303](https://github.com/AtomiCloud/nitroso.zinc/commit/35b03035c8a41c3b2c7333ed4db506cd90c80668))

## [1.8.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.8.1...v1.8.2) (2023-12-21)


### 🐛 Bug Fixes 🐛

* incorrect descope config for pikachu and raichu ([4e52e44](https://github.com/AtomiCloud/nitroso.zinc/commit/4e52e449378e0a01900e5198f5d38ab8ede1d5e7))

## [1.8.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.8.0...v1.8.1) (2023-12-20)


### 🐛 Bug Fixes 🐛

* incorrect descope id ([a2e6c58](https://github.com/AtomiCloud/nitroso.zinc/commit/a2e6c585b5caf2383165594b530a4c5c982f219c))

## [1.8.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.7.0...v1.8.0) (2023-12-18)


### ✨ Features ✨

* allow for reserving ([d35424f](https://github.com/AtomiCloud/nitroso.zinc/commit/d35424f0c00f60dadc935f6b25a49f241b1acc1e))

## [1.7.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.6.5...v1.7.0) (2023-12-17)


### ✨ Features ✨

* single passenger per booking ([2ddf421](https://github.com/AtomiCloud/nitroso.zinc/commit/2ddf4216200271263f964bb1ed33f2cd7c508dea))
* tickets field ([f3e5ae7](https://github.com/AtomiCloud/nitroso.zinc/commit/f3e5ae7717634d6229c8286c5d4e7b81fbcf0e0c))

## [1.6.5](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.6.4...v1.6.5) (2023-12-13)


### 🐛 Bug Fixes 🐛

* missing direction for bookings ([0d9980f](https://github.com/AtomiCloud/nitroso.zinc/commit/0d9980f73d3991ca751ebf9b63e967fe9ee1cc16))

## [1.6.4](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.6.3...v1.6.4) (2023-12-12)


### 🐛 Bug Fixes 🐛

* auth with tin role ([c2b73d9](https://github.com/AtomiCloud/nitroso.zinc/commit/c2b73d923d2cb11c91564c517ecfef8a23085c09))

## [1.6.3](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.6.2...v1.6.3) (2023-12-12)


### 🐛 Bug Fixes 🐛

* missing tzdata in Docker container ([1554ed5](https://github.com/AtomiCloud/nitroso.zinc/commit/1554ed5603590c49cc21f7ba2d393fc914db79d6))

## [1.6.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.6.1...v1.6.2) (2023-12-12)


### 🐛 Bug Fixes 🐛

* incorrect Direction swagger ([11f2f86](https://github.com/AtomiCloud/nitroso.zinc/commit/11f2f8621bc8dc47e75897568377a69a522348c7))

## [1.6.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.6.0...v1.6.1) (2023-12-12)


### 🐛 Bug Fixes 🐛

* swagger parameter name match case from FromRoute attributes ([305676c](https://github.com/AtomiCloud/nitroso.zinc/commit/305676ca1666fc0f00dbb130a61eaa97899818ea))

## [1.6.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.5.0...v1.6.0) (2023-12-12)


### ✨ Features ✨

* configuration for CountSyncer ([1b19f04](https://github.com/AtomiCloud/nitroso.zinc/commit/1b19f04307ddd560ddb480def83d79e83144e82f))


### 🐛 Bug Fixes 🐛

* change stream name ([51b66a1](https://github.com/AtomiCloud/nitroso.zinc/commit/51b66a15a77299b5ac3264b42447ed4db4e26280))

## [1.5.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.4.0...v1.5.0) (2023-12-12)


### ✨ Features ✨

* OTEL redis support ([4606ef1](https://github.com/AtomiCloud/nitroso.zinc/commit/4606ef1f945eb86ece4805aa536da4235254d171))

## [1.4.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.3.1...v1.4.0) (2023-12-06)


### ✨ Features ✨

* base values don't use fullnameOverride ([90d7663](https://github.com/AtomiCloud/nitroso.zinc/commit/90d76631c07afba0d84a91c97c9fd1616c678af5))

## [1.3.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.3.0...v1.3.1) (2023-12-06)


### 🐛 Bug Fixes 🐛

* use fullnameOverride ([3ff12cc](https://github.com/AtomiCloud/nitroso.zinc/commit/3ff12ccd6f3f75b109ef81f6140a88a5671a2bc2))

## [1.3.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.2.0...v1.3.0) (2023-12-06)


### ✨ Features ✨

* ARM iamges ([419581e](https://github.com/AtomiCloud/nitroso.zinc/commit/419581ee318cbeaf2e146d0dbf7511a6bbc59747))


### 🐛 Bug Fixes 🐛

* ARM build for .NET ([020e458](https://github.com/AtomiCloud/nitroso.zinc/commit/020e458611f2c037a6cb6e45851e9658440c4436))
* remove TARGETARCH from ef binary ([72be07d](https://github.com/AtomiCloud/nitroso.zinc/commit/72be07d798b51a4b5d9764905f0c67c335bc4873))

## [1.2.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.1.0...v1.2.0) (2023-12-06)


### ✨ Features ✨

* booking controller streams to redis ([d645375](https://github.com/AtomiCloud/nitroso.zinc/commit/d645375d3dad3380b60580ce861239518eb40dd3))

## [1.1.0](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.0.4...v1.1.0) (2023-12-03)


### ✨ Features ✨

* booking ([6c1d218](https://github.com/AtomiCloud/nitroso.zinc/commit/6c1d2185b9c915f75e898c8b48134da1bf6ca19d))
* initial prototype ([693a9d7](https://github.com/AtomiCloud/nitroso.zinc/commit/693a9d785bcefc7051dfdde7c4e3ed4d3bbf4d0f))
* passenger ([6397cca](https://github.com/AtomiCloud/nitroso.zinc/commit/6397cca33162b9d0f910552e27761f020c87fa0b))
* schedules ([097ccce](https://github.com/AtomiCloud/nitroso.zinc/commit/097ccce8cb2b5dd71cf7449e18bdb27e90965046))
* timings ([fdd4720](https://github.com/AtomiCloud/nitroso.zinc/commit/fdd4720ece88eb96ac35ed772450e3fab0464803))


### 🐛 Bug Fixes 🐛

* all roslyn warnings ([35242fa](https://github.com/AtomiCloud/nitroso.zinc/commit/35242fa3a6928488a8b06441e5fa670ce3ed06b5))

## [1.0.4](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.0.3...v1.0.4) (2023-11-25)


### 🐛 Bug Fixes 🐛

* allow tmp folder mount ([0bf5a63](https://github.com/AtomiCloud/nitroso.zinc/commit/0bf5a633250fcb6dea623ca7e0f7e65729184999))

## [1.0.3](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.0.2...v1.0.3) (2023-11-24)


### 🐛 Bug Fixes 🐛

* enable SSL for production ([a8b1773](https://github.com/AtomiCloud/nitroso.zinc/commit/a8b1773e86fd0845c10c06c54504d318f7fb566c))

## [1.0.2](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.0.1...v1.0.2) (2023-11-24)


### 🐛 Bug Fixes 🐛

* remove migration TTL ([be0c6ac](https://github.com/AtomiCloud/nitroso.zinc/commit/be0c6acc5f3c099ceb2235fd315a8d7490c27c97))

## [1.0.1](https://github.com/AtomiCloud/nitroso.zinc/compare/v1.0.0...v1.0.1) (2023-11-24)


### 🐛 Bug Fixes 🐛

* enable flag for helm chart ([9916df4](https://github.com/AtomiCloud/nitroso.zinc/commit/9916df4a3654d4977c6d1e2f3003c1d7aaf13036))
* incorrect lock file ([b026fac](https://github.com/AtomiCloud/nitroso.zinc/commit/b026fac7e0285480b0c8994b80a09ef9cd300937))

## 1.0.0 (2023-11-24)


### ✨ Features ✨

* initial commit ([05891bf](https://github.com/AtomiCloud/nitroso.zinc/commit/05891bff739f01d25aaba95e3ab0d8f7ebb62b8c))


### 🔼 Dependency Upstreams 🔼

* update dotnet-ef and fluent validation ([17d3d10](https://github.com/AtomiCloud/nitroso.zinc/commit/17d3d100ccba844577f41815e778626be8387ad3))
