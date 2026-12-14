var WidgetMetadata = {
  id:"liuguang.series", title:"环球剧集", author:"流光影院", version:"1.0.0",
  description:"节目表与剧集信息来自 TVmaze（tvmaze.com，CC BY-SA）。",
  modules:[
    {id:"schedule",title:"今日节目",functionName:"schedule",params:[{name:"country",type:"enum",label:"地区",
     enumOptions:[{title:"美国",value:"US"},{title:"英国",value:"GB"},{title:"日本",value:"JP"},{title:"韩国",value:"KR"}]}]},
    {id:"find",title:"原名查剧",functionName:"findSeries",type:"search",params:[{name:"keyword",label:"剧名",type:"string",required:true}]}
  ]
};
function asItem(x) {
  const show = x.show;
  return {id:show.id, title:show.name, posterPath:show.image?.medium, releaseDate:x.airdate || show.premiered,
    rating:show.rating?.average, subTitle:x.airtime || show.language,
    description:(show.summary || "").replace(/<[^>]+>/g,"")};
}
async function schedule(params) {
  const r = await Widget.http.get("https://api.tvmaze.com/schedule",{params});
  if (!Array.isArray(r.data)) throw Error("schedule");
  const known = new Set();
  return r.data.filter(x => x.show && !known.has(x.show.id) && known.add(x.show.id)).map(asItem);
}
async function findSeries({keyword}) {
  const r = await Widget.http.get("https://api.tvmaze.com/search/shows",{params:{q:keyword}});
  return r.data.map(asItem);
}
