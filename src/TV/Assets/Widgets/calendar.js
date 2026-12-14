var WidgetMetadata = {
  id:"liuguang.calendar", title:"番剧日历", author:"流光影院", version:"1.0.0",
  description:"数据来自 Bangumi 番组计划。选择放送日，点片名搜索自己的片源。",
  modules:[{id:"week", title:"每周放送", functionName:"calendar", type:"media_list", params:[
    {name:"day", type:"enum", label:"播出日", enumOptions:["今天","周一","周二","周三","周四","周五","周六","周日","整周"]}
  ]}]
};
async function calendar({day}) {
  const r = await Widget.http.get("https://api.bgm.tv/calendar");
  if (!Array.isArray(r.data)) throw Error("calendar");
  const idx = WidgetMetadata.modules[0].params[0].enumOptions.indexOf(day);
  const target = idx || new Date().getDay() || 7;
  return r.data.filter(d => idx === 8 || d.weekday.id === target).flatMap(d =>
    d.items.map(x => ({id:x.id,title:x.name_cn || x.name,posterPath:x.images?.common || x.images?.large,
      subTitle:d.weekday.cn, rating:x.rating?.score, description:x.summary || x.name})));
}
