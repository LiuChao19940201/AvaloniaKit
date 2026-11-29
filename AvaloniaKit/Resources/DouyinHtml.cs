namespace AvaloniaKit.Resources;

// ══════════════════════════════════════════════════════════════════════════════
//  DouyinHtml — 抖音短视频页面（一份 HTML，三端复用）
//  · 视频源：公开短视频 API（302 → CDN mp4），video 标签直连不受 CORS 限制
//  · 界面还原：全屏竖屏视频、右侧头像/点赞/评论/收藏/分享/唱片、底部作者与
//    文案、音乐跑马灯、底部细进度条、加载转圈
//  · 图像：博主/评论头像用 qlogo.cn（随机 QQ 号→真实头像，国内直连），
//    主页作品用按博主固定的 picsum.photos 演示图；加载失败自动回退
//    字母/渐变占位，不依赖网络也不留白
//  · 交互：上滑/下滑（触摸+滚轮）切换视频、单击暂停/播放、双击飘红心点赞
//  · 返回：由宿主 Avalonia 标题栏的统一返回按钮处理（覆盖层从标题栏下方开始，
//    HTML 内不再自绘返回按钮）
//  · 关注/推荐 Tab 由宿主 Avalonia 标题栏承载（HTML 不再自绘 Tab），切 Tab 时
//    宿主以对应初始状态重建覆盖层（Build 注入 Tab + 关注列表）
//  · 关注：信息流头像“+”号 / 主页关注按钮 → sendHost 上报宿主持久化；
//    关注 Tab 只刷已关注博主视频，顶部横条展示关注列表，空关注显引导页
//  · JS→宿主消息：app://xxx 导航拦截（Desktop/Android/iOS）或
//    postMessage 'douyin-msg:app://xxx'（Browser iframe）
// ══════════════════════════════════════════════════════════════════════════════
public static class DouyinHtml
{
    public const string GoBackScript = "if (typeof window.douyinGoBack === 'function') window.douyinGoBack();";

    /// <summary>按初始状态生成页面（activeTab：0=关注 1=推荐；followsJson：[{"n":"名","a":"头像URL"},…]）</summary>
    public static string Build(int activeTab, string followsJson)
        => Template.Replace("__INIT_TAB__", activeTab.ToString())
                   .Replace("__INIT_FOLLOWS__", followsJson);

    private const string Template = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no"/>
<style>
  * { margin:0; padding:0; box-sizing:border-box; -webkit-tap-highlight-color:transparent; }
  html,body { width:100%; height:100%; overflow:hidden; background:#000;
              font-family:-apple-system,'PingFang SC','Microsoft YaHei',sans-serif;
              user-select:none; -webkit-user-select:none; }
  #stage { position:fixed; inset:0; overflow:hidden; background:#000; touch-action:none; }
  #videoTrack { position:absolute; inset:0; pointer-events:none; will-change:transform; }
  #videoTrack video { position:absolute; left:0; width:100%; height:100%;
                     object-fit:contain; background:#000; }

  /* 关注 Tab：顶部关注博主横条（Tab 本体在宿主 Avalonia 标题栏） */
  .fstrip { position:fixed; top:0; left:0; right:0; z-index:30; display:none;
            gap:14px; padding:10px 14px 8px; overflow-x:auto;
            background:linear-gradient(#00000088,transparent); }
  .fstrip .fs { flex:none; display:flex; flex-direction:column; align-items:center;
                gap:4px; width:56px; }
  .fstrip .fa { width:44px; height:44px; border-radius:50%; border:2px solid #ffffff88;
                position:relative; overflow:hidden; color:#fff; font-weight:700;
                display:flex; align-items:center; justify-content:center;
                background:linear-gradient(135deg,#7F7FD5,#86A8E7,#91EAE4); }
  .fstrip .fa img { position:absolute; inset:0; width:100%; height:100%; object-fit:cover; }
  .fstrip .fn { font-size:11px; color:#ffffffcc; max-width:56px; overflow:hidden;
                text-overflow:ellipsis; white-space:nowrap; }
  /* 关注 Tab 空状态引导 */
  .fempty { position:fixed; inset:0; z-index:15; display:none; flex-direction:column;
            align-items:center; justify-content:center; gap:12px; color:#fff; pointer-events:none; }
  .fempty .sub { color:#ffffff80; font-size:13px; }

  /* 右侧操作栏 */
  .side { position:fixed; right:10px; bottom:120px; z-index:20;
          display:flex; flex-direction:column; align-items:center; gap:20px; }
  .avatar { width:50px; height:50px; border-radius:50%; border:2px solid #fff;
            background:linear-gradient(135deg,#7F7FD5,#86A8E7,#91EAE4);
            display:flex; align-items:center; justify-content:center;
            color:#fff; font-size:20px; font-weight:700; position:relative; }
  /* ★ 真实头像图：盖在字母占位上，加载失败隐藏露出占位 */
  .avatar img { position:absolute; inset:0; width:100%; height:100%;
                border-radius:50%; object-fit:cover; }
  .avatar .plus { position:absolute; bottom:-9px; left:50%; transform:translateX(-50%);
                  width:19px; height:19px; border-radius:50%; background:#FE2C55;
                  color:#fff; font-size:14px; line-height:19px; text-align:center; z-index:2; }
  .act { display:flex; flex-direction:column; align-items:center; gap:3px; color:#fff; }
  .act .ico { font-size:32px; filter:drop-shadow(0 1px 3px #0008); transition:transform .12s; }
  .act .num { font-size:12px; color:#fffffff0; }
  .act.liked .ico { color:#FE2C55; }
  .disc { width:46px; height:46px; border-radius:50%; margin-top:4px;
          background:radial-gradient(circle at 50% 50%, #444 18%, #111 60%);
          border:6px solid #222; display:flex; align-items:center; justify-content:center;
          font-size:16px; animation:spin 6s linear infinite; }
  @keyframes spin { to { transform:rotate(360deg); } }

  /* 底部信息 */
  .info { position:fixed; left:14px; right:86px; bottom:44px; z-index:20; color:#fff; }
  .who  { font-size:17px; font-weight:700; text-shadow:0 1px 3px #0008; }
  .txt  { margin-top:7px; font-size:14px; line-height:1.5; color:#ffffffe8;
          text-shadow:0 1px 3px #0008; display:-webkit-box; -webkit-line-clamp:2;
          -webkit-box-orient:vertical; overflow:hidden; }
  .music { margin-top:9px; display:flex; align-items:center; gap:6px;
           font-size:13px; color:#ffffffd0; width:70%; overflow:hidden; }
  .music .mq { white-space:nowrap; animation:mq 7s linear infinite; }
  @keyframes mq { 0%{transform:translateX(100%)} 100%{transform:translateX(-100%)} }

  /* 暂停时显示的进度条 */
  .prog { position:fixed; left:0; right:0; bottom:0; height:3px; z-index:25; background:#ffffff44;
          display:none; pointer-events:none; }
  .prog i { display:block; height:100%; width:0; background:#ffffffcc; }

  /* 加载/暂停/飘心 */
  .spin { position:fixed; left:50%; top:50%; z-index:26; width:34px; height:34px;
          margin:-17px 0 0 -17px; border-radius:50%; border:3px solid #ffffff30;
          border-top-color:#fff; animation:spin 0.8s linear infinite; display:none; pointer-events:none; }
  .pauseIco { position:fixed; left:50%; top:50%; z-index:26; transform:translate(-50%,-50%);
              font-size:64px; color:#ffffff55; display:none; text-shadow:0 2px 8px #0004; pointer-events:none; }
  .heart { position:fixed; z-index:27; font-size:74px; color:#FE2C55; pointer-events:none;
           animation:pop 0.85s ease-out forwards; text-shadow:0 2px 10px #0005; }
  @keyframes pop { 0%{transform:scale(0) rotate(-14deg); opacity:0}
                   18%{transform:scale(1.25) rotate(6deg); opacity:1}
                   45%{transform:scale(1)} 100%{transform:scale(1) translateY(-90px); opacity:0} }
  .toast { position:fixed; left:50%; top:14%; transform:translateX(-50%); z-index:28;
           background:#000000b0; color:#fff; font-size:13px; padding:8px 16px;
           border-radius:18px; opacity:0; transition:opacity .25s; }

  /* ══ 评论弹层 ══ */
  .mask { position:fixed; inset:0; z-index:40; background:#00000080;
          opacity:0; pointer-events:none; transition:opacity .22s; }
  .mask.on { opacity:1; pointer-events:auto; }
  .sheet { position:fixed; left:0; right:0; bottom:0; height:66%; z-index:41;
           background:#161823; border-radius:16px 16px 0 0;
           transform:translateY(105%); transition:transform .28s cubic-bezier(.2,.8,.3,1);
           display:flex; flex-direction:column; }
  .sheet.on { transform:translateY(0); }
  .sheet-hd { position:relative; padding:14px 0 10px; text-align:center;
              color:#ffffffd0; font-size:13px; flex:none; }
  .sheet-x { position:absolute; right:6px; top:6px; width:36px; height:36px;
             display:flex; align-items:center; justify-content:center;
             color:#ffffff90; font-size:16px; }
  .sheet-list { flex:1; overflow-y:auto; padding:2px 14px 12px;
                -webkit-overflow-scrolling:touch; }
  .c-item { display:flex; gap:10px; padding:10px 0; }
  .c-ava { width:36px; height:36px; border-radius:50%; flex:none;
           display:flex; align-items:center; justify-content:center;
           color:#fff; font-size:15px; font-weight:700;
           position:relative; overflow:hidden; }
  .c-ava img { position:absolute; inset:0; width:100%; height:100%; object-fit:cover; }
  .c-body { flex:1; min-width:0; }
  .c-name { font-size:13px; color:#ffffff80; }
  .c-text { font-size:14.5px; color:#fff; line-height:1.45; margin-top:3px; }
  .c-meta { font-size:12px; color:#ffffff59; margin-top:4px; }
  .c-like { flex:none; text-align:center; color:#ffffff73; font-size:12px;
            padding-top:4px; min-width:30px; }
  .c-like .h { font-size:16px; display:block; }
  .c-like.on { color:#FE2C55; }
  .sheet-input { flex:none; display:flex; align-items:center; gap:10px;
                 padding:10px 14px calc(12px + env(safe-area-inset-bottom));
                 border-top:1px solid #ffffff14; }
  .fake-in { flex:1; background:#ffffff14; color:#ffffff60; font-size:14px;
             border-radius:18px; padding:9px 14px; }
  .sheet-input span { font-size:20px; color:#ffffffb0; }

  /* ══ 博主主页 ══ */
  .profile { position:fixed; inset:0; z-index:50; background:#121420;
             transform:translateX(102%); transition:transform .26s cubic-bezier(.2,.8,.3,1);
             overflow-y:auto; -webkit-overflow-scrolling:touch; }
  .profile.on { transform:translateX(0); }
  .p-cover { position:relative; height:176px; overflow:hidden; cursor:pointer;
             background:linear-gradient(120deg,#2b2f4a,#4a2b3d,#1c2b3a);
             background-size:200% 200%; animation:flow 8s ease infinite; }
  .p-cover img { position:absolute; inset:0; width:100%; height:100%;
                 object-fit:cover; object-position:center 25%; display:block;
                 transition:opacity .18s ease; }
  .p-cover::after { content:''; position:absolute; inset:0; pointer-events:none;
                    background:linear-gradient(to bottom,rgba(0,0,0,0.06) 0%,rgba(18,20,32,0.48) 72%,#121420 100%); }
  @keyframes flow { 0%{background-position:0% 50%} 50%{background-position:100% 50%}
                    100%{background-position:0% 50%} }
  .p-head { position:relative; z-index:2; padding:0 16px 14px; margin-top:-38px; }
  .p-avatar { width:76px; height:76px; border-radius:50%; border:3px solid #121420;
              display:flex; align-items:center; justify-content:center;
              color:#fff; font-size:30px; font-weight:700; position:relative;
              background:linear-gradient(135deg,#7F7FD5,#86A8E7,#91EAE4); }
  .p-avatar img { position:absolute; inset:0; width:100%; height:100%;
                  border-radius:50%; object-fit:cover; }
  .p-name { margin-top:10px; color:#fff; font-size:20px; font-weight:700; }
  .p-id { margin-top:4px; color:#ffffff66; font-size:12.5px; }
  .p-stats { margin-top:12px; color:#ffffff80; font-size:13px;
             display:flex; gap:18px; }
  .p-stats b { color:#fff; font-size:16px; margin-right:4px; }
  .p-bio { margin-top:10px; color:#ffffffcc; font-size:13.5px; line-height:1.5; }
  .p-btn { margin-top:14px; background:#FE2C55; color:#fff; text-align:center;
           font-size:15px; font-weight:600; border-radius:6px; padding:11px 0; }
  .p-btn.done { background:#ffffff1f; color:#ffffffb3; }
  .p-tabs { display:flex; margin-top:6px; border-bottom:1px solid #ffffff14; }
  .p-tabs span { flex:1; text-align:center; padding:11px 0; font-size:14px;
                 color:#ffffff66; }
  .p-tabs .on { color:#fff; font-weight:600; position:relative; }
  .p-tabs .on::after { content:''; position:absolute; left:50%; bottom:0;
                       transform:translateX(-50%); width:32px; height:2.5px;
                       background:#FACE15; border-radius:2px; }
  .p-grid { display:grid; grid-template-columns:repeat(3,1fr); gap:2px; padding:2px; }
  .p-cell { position:relative; aspect-ratio:3/4; min-height:140px; overflow:hidden; border:0; }
  .p-cell img { position:absolute; inset:0; width:100%; height:100%; object-fit:cover; }
  .work-viewer { position:fixed; inset:0; z-index:51; display:none; align-items:center;
                 justify-content:center; background:#000; color:#fffc; }
  .work-viewer.on { display:flex; }
  .work-viewer img { max-width:100%; max-height:100%; object-fit:contain; }
</style>
</head>
<body>
<div id="stage">
  <div id="videoTrack"></div>
</div>

<div class="fstrip" id="fstrip"></div>
<div class="fempty" id="fempty">
  <div style="font-size:44px">&#129309;</div>
  <div style="font-size:16px;font-weight:600">还没有关注的人</div>
  <div class="sub">去「推荐」刷视频，点头像上的 + 关注博主吧</div>
</div>

<div class="side">
  <div class="avatar" id="avatar"><span id="avaTxt">A</span><img id="avaImg" alt=""/><span class="plus" id="plusBtn">+</span></div>
  <div class="act" id="btnLike"><span class="ico">&#10084;</span><span class="num" id="numLike">12.3w</span></div>
  <div class="act" id="btnCmt"><span class="ico">&#128172;</span><span class="num" id="numCmt">8592</span></div>
  <div class="act"><span class="ico">&#11088;</span><span class="num" id="numFav">2.1w</span></div>
  <div class="act"><span class="ico">&#10148;</span><span class="num" id="numShare">6034</span></div>
  <div class="disc">&#127925;</div>
</div>

<div class="info">
  <div class="who" id="who">@小可爱</div>
  <div class="txt" id="txt">记录美好生活～</div>
  <div class="music">&#127926;<div class="mq" id="mq">创作的原声 - 抖音热门BGM</div></div>
</div>

<div class="prog" id="progress"><i id="bar"></i></div>
<div class="spin" id="spin"></div>
<div class="pauseIco" id="pauseIco">&#9654;</div>
<div class="toast" id="toast"></div>

<!-- 评论弹层 -->
<div class="mask" id="cmtMask"></div>
<div class="sheet" id="cmtSheet">
  <div class="sheet-hd"><span id="cmtCount">0条评论</span><span class="sheet-x" id="cmtClose">&#10005;</span></div>
  <div class="sheet-list" id="cmtList"></div>
  <div class="sheet-input"><div class="fake-in">善语结善缘，恶语伤人心…</div><span>@</span><span>&#128522;</span></div>
</div>

<!-- 宿主标题栏返回按顺序关闭作品预览、博主主页和信息流 -->
<div class="profile" id="profilePage">
  <div class="p-cover" id="pCover"><img id="pCoverImg" alt=""/></div>
  <div class="p-head">
    <div class="p-avatar" id="pAvatar"><span id="pAvaTxt">A</span><img id="pAvaImg" alt=""/></div>
    <div class="p-name" id="pName">@小可爱</div>
    <div class="p-id" id="pId">抖音号：dy10086</div>
    <div class="p-stats">
      <span><b id="pLikes">12.3w</b>获赞</span>
      <span><b id="pFollow">321</b>关注</span>
      <span><b id="pFans">8.8w</b>粉丝</span>
    </div>
    <div class="p-bio" id="pBio">分享生活中的美好瞬间 ✨ 商务合作请私信</div>
    <div class="p-btn" id="pFollowBtn">+ 关注</div>
  </div>
  <div class="p-tabs"><span class="on" id="pTabWorks">作品</span><span id="pTabLikes">喜欢</span></div>
  <div class="p-grid" id="pGrid"></div>
</div>
<div class="work-viewer" id="workViewer" role="dialog" aria-label="作品图片">
  <span id="workStatus" role="status" hidden></span>
</div>

<script>
(function(){
  // ── 视频源池：公开短视频 API（302 → CDN mp4），带随机参数防缓存 ──
  var apis = [
    'https://api.yujn.cn/api/zzxjj.php?type=video',
    'https://api.yujn.cn/api/xjj.php?type=video',
    'https://api.yujn.cn/api/nvda.php?type=video',
    'https://api.yujn.cn/api/manhuay.php?type=video'
  ];
  var names  = ['小可爱','阿May','旅行日记','美食家阿伟','街拍先生','山海故事','奶茶不加冰','慢生活研究所',
                '是阿柚啊','午后阳光','城市漫游者','会飞的鱼','麦子熟了','一只柯基','海边的卡夫卡','鹿归林',
                '桃气少女','老张的日常','摄影师K','元气少年','云端漫步','小鹿乱撞','阿泽Vlog','甜筒不加料',
                '追风少年','夏天的风','木木的手账','大力出奇迹','阿七拍拍','橘子汽水','山野来信','阿浩爱运动',
                '小满','深夜食堂','会画画的猫','浪里个浪','阿蓝的相册','闲不住的多多','南方的冬','西瓜味的夏天',
                '阿满的厨房','行走的地图','小尾巴','喵星研究所','日落收藏家','阿哲','小城故事','爱睡觉的猪'];
  var texts  = ['记录美好生活的每一个瞬间 #日常 #治愈','这条视频拍了三个小时，值了！#vlog',
                '谁能拒绝这样的风景呢 #旅行 #风光','今日份快乐已送达 #开心 #日常碎片',
                '第一次尝试这样拍，效果意外的好 #创意','慢下来，生活其实很美 #治愈系 #慢生活',
                '这个BGM也太上头了吧 #音乐 #热门','周末的正确打开方式 #周末 #放松',
                '跟着我镜头看世界 #风景 #旅行日记','平凡的一天也值得被记录 #生活',
                '谁懂啊这也太治愈了 #治愈 #日常','学会了记得点赞收藏哦 #教程 #干货',
                '这一刻突然觉得很幸福 #vlog #生活碎片','阳光正好，微风不燥 #晴天 #出片',
                '拍了好久终于满意了 #摄影 #出片','生活需要一点仪式感 #日常 #氛围感',
                '今天也是元气满满的一天 #正能量','分享一个我最近很爱的地方 #探店 #宝藏',
                '不期而遇的美好 #随手拍','愿你我都被生活温柔以待 #治愈系',
                '这波操作我给满分 #高能 #热门','人间烟火气最抚凡人心 #生活 #美食',
                '收藏这条，周末就出发 #攻略','简单的快乐最动人 #日常vlog'];
  var musics = ['创作的原声 - 抖音热门BGM','夏天的风 - 温柔女声版','Sunny Day - Chill Beats',
                '人间烟火 - 治愈钢琴曲','热门卡点BGM - DJ版','晚风轻拂 - 民谣弹唱',
                '海边的旋律 - Lo-Fi','漫步云端 - 轻音乐','城市夜色 - Deep House',
                '温柔告白 - 吉他版','旅途 - 纯音乐','初夏 - 钢琴曲',
                '星空下 - 治愈系','慢摇时光 - Remix','清晨第一缕阳光 - BGM','热门神曲 - 卡点版'];

  var stage = document.getElementById('stage'), track = document.getElementById('videoTrack');
  var progress = document.getElementById('progress'), bar = document.getElementById('bar');
  var spin = document.getElementById('spin'), pauseIco = document.getElementById('pauseIco');
  var toast = document.getElementById('toast');
  var toastTimer = 0, retryTimer = 0;
  var clips = [], clipLimit = 6, currentIndex = -1;
  var drag = null, dragOffset = 0, settling = false, lastTap = 0;

  // ── 宿主注入的初始状态：Tab（0=关注 1=推荐）与已关注列表 [{n,a}] ──
  var isFollowTab = __INIT_TAB__ === 0;
  var follows = __INIT_FOLLOWS__;

  function currentClip(){ return clips[currentIndex]; }

  function isFollowed(name){
    for (var i = 0; i < follows.length; i++) if (follows[i].n === name) return true;
    return false;
  }

  // ── JS→宿主消息：原生端 app:// 导航拦截；Browser iframe 用 postMessage ──
  function sendHost(url){
    if (window.parent !== window){
      try { window.parent.postMessage('douyin-msg:' + url, '*'); } catch(e){}
    } else {
      location.href = url;
    }
  }

  // ── 覆盖层状态：评论/主页打开时屏蔽切视频与播放切换手势 ──
  function overlayOpen(){
    return document.getElementById('cmtSheet').classList.contains('on') ||
           document.getElementById('profilePage').classList.contains('on');
  }

  function rndNum(){ var n = Math.random()*30; return n>10 ? n.toFixed(1)+'w' : Math.floor(n*9000+500)+''; }
  function pick(a){ return a[Math.floor(Math.random()*a.length)]; }

  // ★ 真实头像：随机 QQ 号的 qlogo 头像（国内 CDN 直连，失败时回退字母占位）
  function qqAvatar(){
    return 'https://q' + (1 + Math.floor(Math.random()*4)) +
           '.qlogo.cn/g?b=qq&nk=' + Math.floor(1e8 + Math.random()*2.4e9) + '&s=100';
  }

  // ★ 不与上一次重复的随机选取（避免“同一博主连着刷”的重复感）
  function pickNoRepeat(a, last){
    if (a.length < 2) return a[0];
    var v; do { v = pick(a); } while (v === last);
    return v;
  }
  var _lastApi = '';
  function nextApi(){
    var u = pickNoRepeat(apis, _lastApi);
    _lastApi = u;
    return u;
  }

  function showToast(t){
    toast.textContent = t; toast.style.opacity = 1;
    clearTimeout(toastTimer);
    toastTimer = setTimeout(function(){ toast.style.opacity = 0; }, 1300);
  }

  // ── 关注 Tab 空状态：隐藏信息流控件并停掉视频 ──
  function showEmpty(on){
    document.getElementById('fempty').style.display = on ? 'flex' : 'none';
    document.querySelector('.side').style.display = on ? 'none' : 'flex';
    document.querySelector('.info').style.display = on ? 'none' : 'block';
    if (on){
      clearTimeout(retryTimer);
      while (clips.length) removeClip(clips.length - 1);
      currentIndex = -1;
      spin.style.display = 'none'; showPausedUi(false);
    }
  }

  function appendClip(author){
    var previous = clips[clips.length - 1];
    var prevName = previous && previous.name;
    if (!author && isFollowTab){
      var previousAuthor = follows.find(function(f){ return f.n === prevName; });
      author = pickNoRepeat(follows, previousAuthor);
    }
    var video = document.createElement('video');
    video.setAttribute('playsinline', '');
    video.setAttribute('webkit-playsinline', '');
    video.preload = 'auto';
    var clip = {
      video: video, name: author ? author.n : pickNoRepeat(names, prevName),
      avatar: (author && author.a) || qqAvatar(), text: pick(texts), music: pick(musics),
      likes: rndNum(), comments: rndNum(), favorites: rndNum(), shares: rndNum(), liked: false
    };
    ['loadeddata', 'canplay', 'waiting', 'play', 'playing', 'pause', 'timeupdate'].forEach(function(event){
      video.addEventListener(event, function(){ updatePlayback(clip); });
    });
    video.addEventListener('ended', function(){ advanceIfFinished(clip); });
    video.addEventListener('error', function(){
      if (clip === currentClip()) scheduleRetry(clip);
    });
    video.style.top = (clips.length - currentIndex) * 100 + '%';
    clips.push(clip);
    track.appendChild(video);
    video.src = nextApi() + '&_t=' + Date.now() + Math.floor(Math.random()*1000);
    return clip;
  }

  function removeClip(index){
    var video = clips.splice(index, 1)[0].video;
    video.pause();
    video.removeAttribute('src');
    video.load();
    video.remove();
    if (index < currentIndex) currentIndex--;
  }

  function preloadNext(){
    if (clips[currentIndex + 1]) return;
    if (clips.length === clipLimit) removeClip(0);
    appendClip();
  }

  function layoutClips(){
    clips.forEach(function(clip, index){ clip.video.style.top = (index - currentIndex) * 100 + '%'; });
    setDragOffset(0);
  }

  function renderClip(clip){
    document.getElementById('btnLike').classList.toggle('liked', clip.liked);
    document.getElementById('numLike').textContent = clip.likes;
    document.getElementById('numCmt').textContent = clip.comments;
    document.getElementById('numFav').textContent = clip.favorites;
    document.getElementById('numShare').textContent = clip.shares;
    document.getElementById('who').textContent = '@' + clip.name;
    document.getElementById('avaTxt').textContent = clip.name[0];
    avaRetry = 0;
    var avaImg = document.getElementById('avaImg');
    avaImg.style.display = 'block';
    avaImg.src = clip.avatar;
    syncFollowUi();
    document.getElementById('txt').textContent = clip.text;
    document.getElementById('mq').textContent = '@' + clip.name + ' ' + clip.music;
    updatePlayback(clip);
    if (clip.video.error) scheduleRetry(clip);
  }

  function updatePlayback(clip){
    if (clip !== currentClip()) return;
    var video = clip.video;
    spin.style.display = !video.error && video.readyState < (video.paused ? 2 : 3) ? 'block' : 'none';
    showPausedUi(!settling && video.paused && !video.ended && !video.error && video.readyState >= 2);
    bar.style.width = (Number.isFinite(video.duration) && video.duration > 0
      ? video.currentTime / video.duration * 100 : 0) + '%';
  }

  function showPausedUi(paused){
    var display = paused ? 'block' : 'none';
    pauseIco.style.display = display;
    progress.style.display = display;
  }

  function playClip(clip){
    var playback = clip.video.play();
    if (playback) playback.catch(function(){ updatePlayback(clip); });
  }

  function scheduleRetry(clip){
    updatePlayback(clip);
    clearTimeout(retryTimer);
    retryTimer = setTimeout(function(){ advanceIfFinished(clip); }, 400);
  }

  function advanceIfFinished(clip){
    if (clip && clip === currentClip() && !drag && !settling && !overlayOpen() &&
        (clip.video.ended || clip.video.error)) settleFeed(1);
  }

  function showNewClip(author){
    if (isFollowTab && follows.length === 0){ showEmpty(true); return; }
    while (clips.length > currentIndex + 1) removeClip(clips.length - 1);
    var clip = appendClip(author);
    if (currentClip()){
      settleFeed(1);
      return;
    }
    currentIndex = 0;
    showEmpty(false);
    preloadNext();
    layoutClips();
    renderClip(clip);
    playClip(clip);
  }

  // ★ 随机 QQ 头像可能不存在：失败自动换号重试，多次仍失败才回退字母占位
  var avaRetry = 0;
  document.getElementById('avaImg').addEventListener('error', function(){
    var clip = currentClip();
    if (!clip) return;
    if (avaRetry < 2){ avaRetry++; clip.avatar = qqAvatar(); this.src = clip.avatar; }
    else this.style.display = 'none';
  });
  document.getElementById('pAvaImg').addEventListener('error', function(){
    this.style.display = 'none';
  });
  document.getElementById('pCoverImg').addEventListener('load', function(){
    var clip = currentClip();
    var stage = this.dataset.stage || '';
    if (stage !== 'picsum' && (this.naturalWidth < 200 || this.naturalHeight < 200) && clip){
      this.dataset.stage = 'picsum';
      this.src = getAuthorProfile(clip.name).coverFallback;
      return;
    }
    this.style.opacity = '1';
  });
  document.getElementById('pCoverImg').addEventListener('error', function(){
    var clip = currentClip();
    var stage = this.dataset.stage || '';
    if (stage !== 'picsum' && clip){
      this.dataset.stage = 'picsum';
      this.src = getAuthorProfile(clip.name).coverFallback;
      return;
    }
    this.style.display = 'none';
  });
  document.getElementById('pCover').addEventListener('click', function(){
    var img = document.getElementById('pCoverImg');
    if (img && img.style.display !== 'none' && img.src) openWork(img.src);
  });

  // ── 单击立即暂停/播放（零延迟跟手），双击飘心点赞 ──
  function heartAt(x, y){
    var h = document.createElement('div');
    h.className = 'heart'; h.textContent = '\u2764';
    h.style.left = (x - 37) + 'px'; h.style.top = (y - 48) + 'px';
    document.body.appendChild(h);
    setTimeout(function(){ h.remove(); }, 900);
    currentClip().liked = true;
    document.getElementById('btnLike').classList.add('liked');
  }
  function togglePlay(){
    var clip = currentClip();
    if (clip.video.paused) playClip(clip);
    else clip.video.pause();
    updatePlayback(clip);
  }
  function onTap(x, y){
    var now = Date.now();
    if (now - lastTap < 300){          // 双击：点赞飘心，并抵消首击的暂停切换
      lastTap = 0;
      togglePlay();                    // 恢复首击前的播放状态
      heartAt(x, y);
      return;
    }
    lastTap = now;
    togglePlay();                      // ★ 单击立即生效，不再等双击判定延迟
  }

  // ── 手势：同一轨道承载当前和相邻视频，拖动时跟手，松手时吸附 ──
  function trackTransform(offset){ return 'translate3d(0,' + offset * 100 + '%,0)'; }

  function setDragOffset(offset){
    dragOffset = offset;
    track.style.transform = trackTransform(offset);
  }

  function settleFeed(direction){
    if (settling) return;
    var next = direction && clips[currentIndex + direction];
    var from = dragOffset, to = next ? -direction : 0;
    var duration = 240, finishTimer = 0;
    settling = true;
    if (next){
      clearTimeout(retryTimer);
      lastTap = 0;
      showPausedUi(false);
      currentClip().video.pause();
      // 触屏上利用松手事件的播放权限。先暂停上一条，避免声音重叠。
      playClip(next);
    }
    function finish(){
      clearTimeout(finishTimer);
      track.removeEventListener('transitionend', finish);
      track.style.transition = '';
      if (next){
        currentIndex += direction;
        preloadNext();
      }
      layoutClips();
      settling = false;
      var clip = currentClip();
      if (next) renderClip(clip);
      else if (clip.video.error) scheduleRetry(clip);
      else {
        updatePlayback(clip);
        advanceIfFinished(clip);
      }
    }
    if (from === to || window.matchMedia('(prefers-reduced-motion: reduce)').matches){
      finish();
      return;
    }
    // 先提交手指松开时的位置，再让 CSS 把轨道补间到落点。
    track.getBoundingClientRect();
    track.addEventListener('transitionend', finish);
    track.style.transition = 'transform ' + duration + 'ms cubic-bezier(.2,.75,.25,1)';
    setDragOffset(to);
    finishTimer = setTimeout(finish, duration + 60);
  }

  stage.addEventListener('pointerdown', function(e){
    if (!e.isPrimary || e.button !== 0 || drag || settling || overlayOpen()) return;
    drag = { id: e.pointerId, x: e.clientX, y: e.clientY, time: e.timeStamp, axis: '' };
    stage.setPointerCapture(e.pointerId);
  });

  function moveDrag(e){
    var dx = e.clientX - drag.x, dy = e.clientY - drag.y;
    if (!drag.axis && Math.max(Math.abs(dx), Math.abs(dy)) >= 8)
      drag.axis = Math.abs(dy) > Math.abs(dx) ? 'y' : 'x';
    if (drag.axis !== 'y' || !currentClip()) return;
    var offset = Math.max(-1, Math.min(1, dy / stage.clientHeight));
    var direction = dy < 0 ? 1 : -1;
    setDragOffset(clips[currentIndex + direction] ? offset : offset * .12);
  }

  stage.addEventListener('pointermove', function(e){
    if (drag && e.pointerId === drag.id) moveDrag(e);
  });

  stage.addEventListener('pointerup', function(e){
    if (!drag || e.pointerId !== drag.id) return;
    moveDrag(e);
    var gesture = drag;
    drag = null;
    var clip = currentClip();
    if (gesture.axis){
      var horizontal = gesture.axis === 'x';
      var offset = horizontal ? e.clientX - gesture.x : e.clientY - gesture.y;
      var distance = Math.abs(offset);
      var extent = horizontal ? stage.clientWidth : stage.clientHeight;
      var flick = distance >= 36 && e.timeStamp - gesture.time < 220;
      var commit = flick || distance >= Math.min(120, extent * .2);
      if (horizontal){
        if (!commit || !switchTabBySwipe(offset)) advanceIfFinished(clip);
      } else if (clip){
        settleFeed(commit ? (offset < 0 ? 1 : -1) : 0);
      }
    } else if (clip){
      onTap(e.clientX, e.clientY);
    }
  });

  function switchTabBySwipe(offset){
    // 推荐页左滑到关注，关注页右滑回推荐。
    if (isFollowTab ? offset <= 0 : offset >= 0) return false;
    sendHost('app://tab?index=' + (isFollowTab ? '1' : '0'));
    return true;
  }

  function cancelDrag(e){
    if (!drag || drag.id !== e.pointerId) return;
    drag = null;
    if (currentClip()) settleFeed(0);
  }
  stage.addEventListener('pointercancel', cancelDrag);
  stage.addEventListener('lostpointercapture', cancelDrag);

  var wheelDelta = 0, wheelIdle = 0, wheelUsed = false, wheelAxis = '';
  document.addEventListener('wheel', function(e){
    if (overlayOpen() || e.target.closest('.fstrip')) return;
    var axis = Math.abs(e.deltaX) > Math.abs(e.deltaY) ? 'x' : 'y';
    if (axis === 'y' && !currentClip()) return;
    e.preventDefault();
    clearTimeout(wheelIdle);
    wheelIdle = setTimeout(function(){ wheelDelta = 0; wheelUsed = false; }, 180);
    if (drag || settling || wheelUsed) return;
    if (wheelAxis !== axis){ wheelAxis = axis; wheelDelta = 0; }
    var extent = axis === 'x' ? stage.clientWidth : stage.clientHeight;
    var unit = e.deltaMode === 1 ? 16 : e.deltaMode === 2 ? extent : 1;
    wheelDelta += (axis === 'x' ? e.deltaX : e.deltaY) * unit;
    if (Math.abs(wheelDelta) < 40) return;
    wheelUsed = true;
    if (axis === 'x') switchTabBySwipe(-wheelDelta);
    else settleFeed(wheelDelta > 0 ? 1 : -1);
  }, {passive:false});

  document.addEventListener('click', function(e){
    if (drag || settling) e.stopPropagation();
  }, true);

  // ── 右侧操作 ──
  document.getElementById('btnLike').addEventListener('click', function(e){
    e.stopPropagation();
    var clip = currentClip();
    clip.liked = !clip.liked;
    this.classList.toggle('liked', clip.liked);
    if (clip.liked) heartAt(window.innerWidth - 80, window.innerHeight - 300);
  });
  Array.prototype.forEach.call(document.querySelectorAll('.act'), function(el){
    if (el.id === 'btnLike' || el.id === 'btnCmt') return;
    el.addEventListener('click', function(e){ e.stopPropagation(); showToast('演示模式：功能仅供展示'); });
  });
  // ── 关注：信息流头像 + 号（阻止冒泡，不进主页） ──
  document.getElementById('plusBtn').addEventListener('click', function(e){
    e.stopPropagation(); doFollow();
  });
  document.getElementById('avatar').addEventListener('click', function(e){
    e.stopPropagation(); openProfile();
  });
  document.getElementById('who').addEventListener('click', function(e){
    e.stopPropagation(); openProfile();
  });

  // ══ 评论弹层 ════════════════════════════════════════════════
  var cmtPool = [
    '这个必须赞！拍得太好了','前排占座，每天都来打卡','哈哈哈哈笑死我了',
    'BGM 叫什么？求同款','这是在哪里拍的呀，好想去','收藏了，周末就安排',
    '镜头感绝了，求教程','看完舍不得划走的程度','这才是生活该有的样子',
    '三连了，期待更新','每一帧都是壁纸','评论区有同好吗？报到！',
    '被治愈到了，谢谢分享','顶住，不要划走','这拍摄水平可以出道了'
  ];
  var cmtColors = ['#7F7FD5','#E8544C','#3D9F6E','#C97BC3','#5B8DEF','#D8A24B'];

  function buildComments(){
    var list = document.getElementById('cmtList');
    list.innerHTML = '';
    var n = 6 + Math.floor(Math.random() * 6);
    for (var i = 0; i < n; i++){
      var name = pick(names);
      var item = document.createElement('div');
      item.className = 'c-item';
      item.innerHTML =
        '<div class="c-ava" style="background:' + pick(cmtColors) + '">' + name[0] +
        '<img src="' + qqAvatar() + '" alt="" onerror="this.remove()"/></div>' +
        '<div class="c-body"><div class="c-name">' + name + '</div>' +
        '<div class="c-text">' + pick(cmtPool) + '</div>' +
        '<div class="c-meta">' + (1 + Math.floor(Math.random()*23)) + '小时前 · 回复</div></div>' +
        '<div class="c-like"><span class="h">&#9825;</span>' + Math.floor(Math.random()*9000+100) + '</div>';
      item.querySelector('.c-like').addEventListener('click', function(){
        this.classList.toggle('on');
        this.querySelector('.h').innerHTML = this.classList.contains('on') ? '&#10084;' : '&#9825;';
      });
      list.appendChild(item);
    }
    document.getElementById('cmtCount').textContent =
      document.getElementById('numCmt').textContent + '条评论';
  }
  function openComments(){
    buildComments();
    document.getElementById('cmtMask').classList.add('on');
    document.getElementById('cmtSheet').classList.add('on');
  }
  function closeComments(){
    document.getElementById('cmtMask').classList.remove('on');
    document.getElementById('cmtSheet').classList.remove('on');
    advanceIfFinished(currentClip());
  }
  document.getElementById('btnCmt').addEventListener('click', function(e){
    e.stopPropagation(); openComments();
  });
  document.getElementById('cmtClose').addEventListener('click', closeComments);
  document.getElementById('cmtMask').addEventListener('click', closeComments);

  // ══ 博主主页 ══════════════════════════════════════════════
  var bios = ['分享生活中的美好瞬间 ✨ 商务合作请私信','记录平凡日子里的小确幸 ☀︎',
              '爱拍视频的日常博主｜每周三六更新','镜头里的世界比想象更精彩 🎬',
              '一起发现好玩的事物吧｜合作请私信'];
  var gridColors = ['#2E3350','#503048','#2C4638','#4A3A2A','#31425C','#452F2F',
                    '#3B2F52','#2F4A4A','#523F2C'];
  var authorProfiles = new Map();
  var profilePage = document.getElementById('profilePage');
  var workViewer = document.getElementById('workViewer'), workStatus = document.getElementById('workStatus');
  var resumeAfterProfile = false;

  function highResAvatar(url){
    if (!url) return '';
    return url.indexOf('&s=100') >= 0 ? url.replace('&s=100', '&s=640') : url;
  }

  function getAuthorProfile(name){
    if (!authorProfiles.has(name)){
      authorProfiles.set(name, {
        id: 'dy' + Math.floor(Math.random()*90000000+10000000),
        likes: rndNum(), following: Math.floor(Math.random()*500+20), fans: rndNum(), bio: pick(bios),
        workCount: 9 + Math.floor(Math.random()*4), likedCount: 9 + Math.floor(Math.random()*4),
        coverFallback: 'https://picsum.photos/seed/' + encodeURIComponent('dy-cover-' + name) + '/900/420'
      });
    }
    return authorProfiles.get(name);
  }

  function openProfile(){
    var clip = currentClip();
    var profile = getAuthorProfile(clip.name);
    var pCoverImg = document.getElementById('pCoverImg');
    var hdUrl = highResAvatar(clip.avatar);
    pCoverImg.dataset.stage = hdUrl ? 'hd' : 'picsum';
    pCoverImg.style.display = 'block';
    pCoverImg.style.opacity = '0';
    pCoverImg.removeAttribute('src');
    pCoverImg.src = hdUrl || profile.coverFallback;
    document.getElementById('pAvaTxt').textContent = clip.name[0];
    var pImg = document.getElementById('pAvaImg');
    pImg.style.display = 'block';
    pImg.src = clip.avatar;
    document.getElementById('pName').textContent = '@' + clip.name;
    document.getElementById('pId').textContent = '抖音号：' + profile.id;
    document.getElementById('pLikes').textContent = profile.likes;
    document.getElementById('pFollow').textContent = profile.following;
    document.getElementById('pFans').textContent = profile.fans;
    document.getElementById('pBio').textContent = profile.bio;
    syncFollowUi();
    showProfileTab(true);
    profilePage.scrollTop = 0;
    profilePage.classList.add('on');
    resumeAfterProfile = !clip.video.paused && !clip.video.ended;
    clip.video.pause();
    sendHost('app://profile?open=1&t=' + Date.now());
  }

  function closeProfile(){
    profilePage.classList.remove('on');
    var clip = currentClip();
    if (clip && resumeAfterProfile) playClip(clip);
    resumeAfterProfile = false;
    sendHost('app://profile?open=0&t=' + Date.now());
  }

  function showProfileTab(works){
    document.getElementById('pTabWorks').classList.toggle('on', works);
    document.getElementById('pTabLikes').classList.toggle('on', !works);
    var name = currentClip().name;
    var profile = getAuthorProfile(name);
    var count = works ? profile.workCount : profile.likedCount;
    var album = encodeURIComponent('dy-' + name + (works ? '-works-' : '-likes-'));
    var grid = document.getElementById('pGrid');
    grid.textContent = '';
    for (var i = 0; i < count; i++){
      var cell = document.createElement('button');
      cell.type = 'button';
      cell.className = 'p-cell';
      cell.setAttribute('aria-label', '查看图片 ' + (i + 1));
      cell.style.backgroundColor = gridColors[i % gridColors.length];
      var thumbnail = document.createElement('img');
      thumbnail.alt = '';
      thumbnail.loading = 'lazy';
      thumbnail.src = 'https://picsum.photos/seed/' + album + i + '/480/640';
      thumbnail.addEventListener('error', function(){ this.style.display = 'none'; });
      cell.addEventListener('click', function(){ openWork(this.firstElementChild.src); });
      cell.appendChild(thumbnail);
      grid.appendChild(cell);
    }
  }

  function openWork(url){
    var image = document.createElement('img');
    image.alt = '作品图片';
    image.hidden = true;
    workStatus.textContent = '正在加载图片…';
    workStatus.hidden = false;
    image.addEventListener('load', function(){
      if (!image.isConnected) return;
      image.hidden = false;
      workStatus.hidden = true;
    });
    image.addEventListener('error', function(){
      if (image.isConnected) workStatus.textContent = '图片加载失败';
    });
    workViewer.appendChild(image);
    workViewer.classList.add('on');
    image.src = url;
  }

  function closeWork(){
    workViewer.classList.remove('on');
    var image = workViewer.querySelector('img');
    if (image) image.remove();
  }

  window.douyinGoBack = function(){
    if (workViewer.classList.contains('on')) closeWork();
    else if (profilePage.classList.contains('on')) closeProfile();
  };

  document.getElementById('pFollowBtn').addEventListener('click', function(){
    var name = currentClip().name;
    if (isFollowed(name)) doUnfollow(name); else doFollow();
  });
  document.getElementById('pTabWorks').addEventListener('click', function(){
    if (!this.classList.contains('on')) showProfileTab(true);
  });
  document.getElementById('pTabLikes').addEventListener('click', function(){
    if (!this.classList.contains('on')) showProfileTab(false);
  });

  // ══ 关注：本地状态同步 + 上报宿主持久化 ══════════════════════
  function syncFollowUi(){
    var on = isFollowed(currentClip().name);
    document.getElementById('plusBtn').style.display = on ? 'none' : 'block';
    var btn = document.getElementById('pFollowBtn');
    btn.classList.toggle('done', on);
    btn.textContent = on ? '已关注' : '+ 关注';
  }
  function doFollow(){
    var clip = currentClip();
    if (isFollowed(clip.name)) return;
    follows.push({ n: clip.name, a: clip.avatar });
    sendHost('app://follow?n=' + encodeURIComponent(clip.name) +
             '&a=' + encodeURIComponent(clip.avatar) + '&t=' + Date.now());
    showToast('关注成功');
    syncFollowUi(); renderStrip();
  }
  function doUnfollow(name){
    for (var i = follows.length - 1; i >= 0; i--)
      if (follows[i].n === name) follows.splice(i, 1);
    sendHost('app://unfollow?n=' + encodeURIComponent(name) + '&t=' + Date.now());
    showToast('已取消关注');
    syncFollowUi(); renderStrip();
    // 关注 Tab 取消最后一个关注 → 收起主页并显示空状态引导
    if (!isFollowTab) return;
    if (follows.length === 0){
      showEmpty(true);
      closeProfile();
      return;
    }
    for (var index = clips.length - 1; index >= 0; index--){
      if (index !== currentIndex && clips[index].name === name) removeClip(index);
    }
    preloadNext();
    layoutClips();
  }
  // 关注 Tab 顶部横条：展示全部已关注博主，点头像刷该博主的视频
  function renderStrip(){
    var strip = document.getElementById('fstrip');
    strip.style.display = (isFollowTab && follows.length) ? 'flex' : 'none';
    if (!isFollowTab) return;
    strip.innerHTML = '';
    follows.forEach(function(f){
      var d = document.createElement('div');
      d.className = 'fs';
      d.innerHTML = '<div class="fa">' + f.n[0] +
        (f.a ? '<img src="' + f.a + '" alt="" onerror="this.remove()"/>' : '') +
        '</div><div class="fn">' + f.n + '</div>';
      d.addEventListener('click', function(e){
        e.stopPropagation(); showNewClip(f);
      });
      strip.appendChild(d);
    });
  }

  renderStrip();
  showNewClip();
})();
</script>
</body>
</html>
""";
}
