var WidgetMetadata = {
  id:"liuguang.calendar", title:"番剧日历", author:"流光影院", version:"1.1.0",
  description:"数据来自 Bangumi 番组计划。选择放送日，点片名搜索自己的片源。",
  modules:[{id:"week", title:"每周放送", functionName:"calendar", type:"media_list", params:[
    {name:"day", type:"enum", label:"播出日", enumOptions:["今天","周一","周二","周三","周四","周五","周六","周日","整周"]}
  ]},
  {id:"popular",title:"本周口碑",functionName:"popular",type:"media_list",params:[
    {name:"order",type:"enum",label:"排序",enumOptions:["评分","关注人数"]}]},
  {id:"days",title:"一周放送表",functionName:"days",type:"category"},
  {id:"search",title:"查找本周新番",functionName:"searchWeek",type:"search"}]
};
async function calendar({day}) {
  const r = await Widget.http.get("https://api.bgm.tv/calendar");
  if (!Array.isArray(r.data)) throw Error("calendar");
  const idx = WidgetMetadata.modules[0].params[0].enumOptions.indexOf(day);
  const target = idx || new Date().getDay() || 7;
  return r.data.filter(d => idx === 8 || d.weekday.id === target).flatMap(d =>
    d.items.map(x => ({id:x.id,title:x.name_cn || x.name,posterPath:x.images?.common || x.images?.large,
      subTitle:d.weekday.cn, rating:x.rating?.score, description:x.summary || x.name,releaseDate:x.air_date})));
}
function days() {
  return WidgetMetadata.modules[0].params[0].enumOptions.slice(1,8)
    .map(day => ({id:day,name:day,moduleId:"week",params:{day}}));
}
async function popular({order}) {
  const r = await Widget.http.get("https://api.bgm.tv/calendar");
  if (!Array.isArray(r.data)) throw Error("calendar");
  const value = x => (order === "评分" ? x.rating?.score : x.collection?.doing) || 0;
  return r.data.flatMap(d => d.items).filter(x => value(x) > 0)
    .sort((a,b) => value(b)-value(a)).map(x => ({id:x.id,title:x.name_cn || x.name,
      posterPath:x.images?.common || x.images?.large,rating:x.rating?.score,releaseDate:x.air_date,
      subTitle:x.collection?.doing ? x.collection.doing + " 人在看" : "",description:x.summary || x.name}));
}
async function searchWeek({keyword}) {
  const rows = await calendar({day:"整周"});
  const q = String(keyword || "").trim().toLowerCase();
  return rows.filter(x => (x.title + " " + (x.description || "")).toLowerCase().includes(q));
}
