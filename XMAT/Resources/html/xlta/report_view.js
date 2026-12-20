ruleDisplayFunctions = [];

ruleDisplayFunctions["default"] = function(rule){
    var resultTable = $("<table>").addClass("detail-table");
	var headerRow = $("<tr>");
	var resultRow = $("<tr>");
	
	for(elem in rule.ResultData)
	{
		var headerCell = $("<td>").addClass("header").text(elem);
		headerRow.append(headerCell);
		
		var resultCell = $("<td>").addClass("cell").text(rule.ResultData[elem]);
		resultRow.append(resultCell);
	}
	
	resultTable.append(headerRow, resultRow);
	
	return resultTable;
};

ruleDisplayFunctions["Repeated Calls"] = function(rule){
	var results = rule.ResultData;
	
	if(results["Duplicates"] == 0)
	{
		return $("<div>").text("No duplicated calls found.");
	}

	var resultTable = $("<table>").addClass("detail-table");
	var headerRow = $("<tr>");
	var resultRow = $("<tr>");
	
	headerRow.append($("<td>").addClass("header").text("Total Calls"));
	headerRow.append($("<td>").addClass("header").text("Duplicates"));
	headerRow.append($("<td>").addClass("header").text("Percentage"));
	
	resultRow.append($("<td>").addClass("cell").text(results["Total Calls"]));
	resultRow.append($("<td>").addClass("warning").text(results["Duplicates"]));
	resultRow.append($("<td>").addClass("cell").text((Number(results["Percentage"]) * 100).toFixed(2) + "%"));
	
	resultTable.append(headerRow, resultRow);
	
	return resultTable;
};

ruleDisplayFunctions["Throttled Call Detection"] = function(rule){
	var graphLocation = $("<div>").css({"width": "700px", "height": "250px", "float": "center", "padding": "10px"});
	var results = rule.ResultData;
	
	if(results["Throttled Calls"] == 0)
	{
		return $("<div>").text("No throttled calls found.");
	}
	
	var resultTable = $("<table>").addClass("detail-table");
	var headerRow = $("<tr>");
	var resultRow = $("<tr>");
	
	headerRow.append($("<td>").addClass("header").text("Total Calls"));
	headerRow.append($("<td>").addClass("header").text("Throttled Calls"));
	headerRow.append($("<td>").addClass("header").text("Percentage"));
	
	resultRow.append($("<td>").addClass("cell").text(results["Total Calls"]));
	if(rule.Result == "Warning")
	{
		resultRow.append($("<td>").addClass("warning").text(results["Throttled Calls"]).css("background-color", "yellow"));
	}
	else if(rule.Result == "Error")
	{
		resultRow.append($("<td>").addClass("error").text(results["Throttled Calls"]).css("background-color", "red"));
	}
	resultRow.append($("<td>").addClass("cell").text((Number(results["Percentage"]) * 100).toFixed(2) + "%"));
	
	resultTable.append(headerRow, resultRow);
	
	return resultTable;
};

ruleDisplayFunctions["Polling Detection"] = function(rule){
	var count = rule.ResultData["Polling Sequences Found"];
	if(count == 0)
	{
		return $("<div>").text("No polling sequences found.");
	}
	return $("<div>").html("<b>Polling Sequences Found:</b> " + rule.ResultData["Polling Sequences Found"]);
}

ruleDisplayFunctions["Call Frequency"] = function(rule){
	var sustainedExceeded = rule.ResultData["Times Sustained Exceeded"];
	var burstExceeded = rule.ResultData["Times Sustained Exceeded"];
	
	if(sustainedExceeded == 0 && burstExceeded == 0)
	{
		return $("<div>").text("All calls within allowed limits.");
	}
	
	var result = $("<table>").attr("align","center").addClass("detail-table");
	
	result.append($("<tr>").append($("<td>").addClass("header"), $("<td>").addClass("header").text("Sustained"), $("<td>").addClass("header").text("Burst")));
	result.append($("<tr>").append($("<td>").addClass("header").text("Call Period in Seconds"), $("<td>").addClass("cell").text(rule.ResultData["Sustained Call Period"]), $("<td>").addClass("cell").text(rule.ResultData["Burst Call Period"])));
	result.append($("<tr>").append($("<td>").addClass("header").text("Max Calls in Period"),    $("<td>").addClass("cell").text(rule.ResultData["Sustained Call Limit"]),  $("<td>").addClass("cell").text(rule.ResultData["Burst Call Limit"])));

	if(Number(sustainedExceeded) > 0)
	{
	    sustainedExceeded = $("<td>").addClass("error").text(rule.ResultData["Times Sustained Exceeded"]);
	}
	else
	{
	    sustainedExceeded = $("<td>").addClass("cell").text(rule.ResultData["Times Sustained Exceeded"]);
	}
	
	if(Number(burstExceeded) > 0)
	{
	    burstExceeded = $("<td>").addClass("error").text(rule.ResultData["Times Burst Exceeded"]);
	}
	else
	{
	    burstExceeded = $("<td>").addClass("cell").text(rule.ResultData["Times Burst Exceeded"]);
	}
	
	result.append($("<tr>").append($("<td>").addClass("header").text("Times Exceeded"), sustainedExceeded, burstExceeded));
	
	return result;
}

ruleDisplayFunctions["Burst Detection"] = function(rule){
	
	if(rule.ResultData["Total Bursts"] == 0)
	{
		return $("<div>").text("No bursts of calls detected.");
	}
	
	var resultTable = $("<table>").addClass("detail-table");
	var headerRow = $("<tr>");
	var resultRow = $("<tr>");
	
	headerRow.append($("<td>").addClass("header").text("Average Calls Per Second"));
	headerRow.append($("<td>").addClass("header").text("Std. Deviation"));
	headerRow.append($("<td>").addClass("header").text("Min. Calls in Burst"));
	headerRow.append($("<td>").addClass("header").text("Burst Time Window in Seconds"));
	headerRow.append($("<td>").addClass("header").text("Total Bursts Found"));
	
	resultRow.append($("<td>").addClass("cell").text(Number(rule.ResultData["Avg. Calls Per Sec."]).toFixed(3)));
	resultRow.append($("<td>").addClass("cell").text(Number(rule.ResultData["Std. Deviation"]).toFixed(4)));
	resultRow.append($("<td>").addClass("cell").text(rule.ResultData["Burst Size"]));
	resultRow.append($("<td>").addClass("cell").text(rule.ResultData["Burst Window"]));
	
	var totalBursts = $("<td>").addClass("warning").text(rule.ResultData["Total Bursts"]);
	
	resultRow.append(totalBursts);
	
	resultTable.append(headerRow, resultRow);
	
	return resultTable;
};

ruleDisplayFunctions["Small-Batch Detection"] = function(rule){
	if(rule.ResultData["Calls Below Count"] == 0)
	{
		return $("<div>").text("No calls with small batch counts detected.");
	}
	var resultTable = $("<table>").addClass("detail-table");
	var headerRow = $("<tr>");
	var resultRow = $("<tr>");
	
	headerRow.append($("<td>").addClass("header").text("Total Batch Calls"));
	headerRow.append($("<td>").addClass("header").text("Min. Users Allowed"));
	headerRow.append($("<td>").addClass("header").text("Calls Below Count"));
	headerRow.append($("<td>").addClass("header").text("Percent Below Count"));
	
	resultRow.append($("<td>").addClass("cell").text(Number(rule.ResultData["Total Batch Calls"])));
	resultRow.append($("<td>").addClass("cell").text(Number(rule.ResultData["Min. Users Allowed"])));
	resultRow.append($("<td>").addClass("warning").text(rule.ResultData["Calls Below Count"]));
	resultRow.append($("<td>").addClass("cell").text((Number(rule.ResultData["% Below Count"]).toFixed(4) * 100) + "%"));
	
	resultTable.append(headerRow, resultRow);
	
	return resultTable;
};

ruleDisplayFunctions["Batch Frequency"] = function(rule){
	if(rule.ResultData["Times Exceeded"] == 0)
	{
		return $("<div>").text("No batch calls to potentially combine.");
	}
	
	var table = ruleDisplayFunctions["default"](rule);
	$($($(table.children()[0]).children()[1]).children()[2]).addClass("warning");
	
	return table;
};

toggleChildren = function(elem){
	var e = $(elem);
	e.children("div:last-child").slideToggle(100);
	var header = e.children("h4");
	var headerChild = header.children("a");
	if(headerChild.children().text() == "-"){
		headerChild.html("<div style=\"width: 15px; float: left\">+</div>");
	}
	else {
		headerChild.html("<div style=\"width: 15px; float: left\">-</div>");
	}
};

showChildren = function(elem){
	var e = $(elem);
	e.children("div:last-child").show();
	var header = e.children("h4");
	var headerChild = header.children("a");
	headerChild.html("<div style=\"width: 15px; float: left\">-</div>");
};

toggleNext = function(elem){
	var e = $(elem);
	e.next().slideToggle(100);
	var expander = e.children("a");
	if(expander.children().text() == "-"){
		expander.html("<div style=\"width: 15px; float: left\">+</div>");
	}
	else {
		expander.html("<div style=\"width: 15px; float: left\">-</div>");
	}
};

toggleId = function(id){
	var location = $('#' + id);
	toggleChildren(location);
}

jumpToId = function(id) {
	var location = $('#' + id);
	console.log(location);
	showChildren(location);
	$(window).scrollTop(location.offset().top - 120);
};

jumpToCall = function(id) {
	var location = $('#' + id);
	$(window).scrollTop(location.offset().top - 120);
};

jumpToTop = function() {
	$(window).scrollTop(0);
}

// API only selects the text shown for an endpoint. Graph categories, series and table rows
// belong to the stable endpoint identity (its kind and logical name), and a Uri shared by
// several endpoints is shown with each endpoint's localized kind.
API = "Uri";
ENDPOINT_ID = "EndpointId";
ENDPOINT_LABEL = "Label";

function endpointId(endpoint) {
	return endpoint[ENDPOINT_ID];
}

function endpointText(endpoint, api) {
	if (api === "Uri" && endpoint[ENDPOINT_LABEL]) {
		return endpoint[ENDPOINT_LABEL];
	}
	return endpoint[api] ? endpoint[api] : endpoint["Uri"];
}

var rules = ["Call Frequency", "Burst Detection", "Throttled Call Detection", "Small-Batch Detection", "Batch Frequency", "Repeated Calls", "Polling Detection"];

var escapeHtml = function(value) {
	return $("<div>").text(value == null ? "" : value).html();
};

// XMAT's theme, which the app's new look gives the page (StatsReportView): the colors of its roles, its data colors
// for the charts' lines, and its type sizes. Without one, as in a report opened from a folder, the page keeps its own
// colors. The app sets window.xmatReportTheme before the page loads, and calls xmatApplyTheme when the theme changes.
var xmatThemeVariables = {
	page: "--xmat-page", well: "--xmat-well", canvas: "--xmat-canvas", text: "--xmat-text",
	textSecondary: "--xmat-text-secondary", border: "--xmat-border", thumb: "--xmat-thumb", track: "--xmat-track",
	notice: "--xmat-notice", fontSize: "--xmat-font-size", titleSize: "--xmat-title-size"
};

function xmatShowTheme(theme) {
	var root = document.documentElement;
	for (var name in xmatThemeVariables) {
		var value = theme ? theme[name] : null;
		if (value === null || value === undefined) {
			root.style.removeProperty(xmatThemeVariables[name]);
		} else {
			root.style.setProperty(xmatThemeVariables[name], typeof value === "number" ? value + "px" : value);
		}
	}
	root.classList.toggle("xmat-theme", !!theme);
}

// Shows the page in THEME, or in its own colors when THEME is null, and draws its charts again.
function xmatApplyTheme(theme) {
	theme = theme || null;
	if (JSON.stringify(theme) === JSON.stringify(window.xmatReportTheme || null)) {
		return;
	}
	window.xmatReportTheme = theme;
	xmatShowTheme(theme);
	if (window.statsPage) {
		statsPage._buildCountsGraph();
		statsPage._buildTimelineGraph();
	}
}

// OPTIONS for a chart in XMAT's theme, when there is one: the plot in the theme's well with grid lines of its border
// color, the bars in the neutral color of XMAT's histograms and the lines in its data colors.
function xmatChartOptions(options, kind) {
	var theme = window.xmatReportTheme;
	if (!theme) {
		return options;
	}
	var themed = {
		grid: { backgroundColor: theme.well, borderWidth: 0, tickColor: theme.border, color: theme.textSecondary },
		legend: { labelBoxBorderColor: theme.border }
	};
	if (kind === "bars") {
		themed.colors = [ theme.bar ];
		themed.series = { bars: { fill: 1, lineWidth: 0 } };
	} else {
		themed.colors = theme.series;
	}
	return $.extend(true, {}, options, themed);
}

if (window.xmatReportTheme) {
	xmatShowTheme(window.xmatReportTheme);
}

// How the analyzed sessions were answered, from analysis-interpretation.js. A missing file or count shows as not
// available, never as zero; an unknown kind name counts as Unknown; values only ever become text. The names match
// Langs/en-us.json STATUS_INTERVENTION_* in the analysis's order.
var interventionKinds = [
	{ kind: "None", name: "No recorded intervention",
		description: "XMAT recorded no response of its own for these requests. Scripts, delays and pauses can still have changed their times." },
	{ kind: "AutoResponder", name: "Mock",
		description: "Mock response: an AutoResponder rule answered the request, and the server wasn't contacted." },
	{ kind: "ProxyGenerated", name: "Proxy",
		description: "Proxy response: XMAT's proxy answered the request itself; the response didn't come from the server." },
	{ kind: "AutoResponderMiss", name: "Unmatched",
		description: "Unmatched request: no AutoResponder rule matched it, so XMAT answered with a local 404, and the server wasn't contacted." },
	{ kind: "AutoResponderDrop", name: "Dropped",
		description: "Dropped: an AutoResponder rule closed the connection without a response." },
	{ kind: "AutoResponderReset", name: "Reset",
		description: "Reset: an AutoResponder rule reset the connection or stream without a response." },
	{ kind: "BreakpointAborted", name: "Aborted",
		description: "Aborted: the operator aborted the request at a breakpoint." },
	{ kind: "BreakpointExpired", name: "Expired",
		description: "Expired: the breakpoint timed out while the request was paused." },
	{ kind: "BreakpointLimit", name: "Pause limit",
		description: "Pause limit: XMAT reached the limit for traffic held at breakpoints." },
	{ kind: "BreakpointRevoked", name: "Revoked",
		description: "Revoked: XMAT could no longer show the capture's paused requests, so it closed the request without a response." },
	{ kind: "ManagedReplayRefused", name: "Refused",
		description: "Refused replay: a replay routed through the capture was changed on the way or left its loopback scope, so XMAT answered it locally instead of sending it." },
	{ kind: "BreakpointEdited", name: "Edited",
		description: "Edited: the operator changed a paused HTTP message before releasing it." },
	{ kind: "Unknown", name: "Unknown",
		description: "Unknown: the capture doesn't record whether XMAT answered or ended the request in the server's place, as in a capture saved before XMAT recorded it." }
];

// The file is loaded rather than linked so that a report without it, as from before XMAT wrote it, still shows.
function loadAnalysisInterpretation(element) {
	var script = document.createElement("script");
	script.src = "analysis-interpretation.js";
	script.onload = function () {
		showAnalysisInterpretation(element, window.analysisInterpretation);
	};
	script.onerror = function () {
		showAnalysisInterpretation(element, null);
	};
	document.head.appendChild(script);
}

function interpretationCount(value) {
	return typeof value === "number" && isFinite(value) && value >= 0 && Math.floor(value) === value ? value : null;
}

// Sessions per kind in interventionKinds order, or null when COUNTS or any count in it is invalid.
function interpretationByKind(counts) {
	if (!Array.isArray(counts)) {
		return null;
	}
	var byKind = interventionKinds.map(function () { return 0; });
	for (var i = 0; i < counts.length; i++) {
		var sessions = counts[i] ? interpretationCount(counts[i].sessions) : null;
		if (sessions === null) {
			return null;
		}
		var index = interventionKinds.length - 1;
		for (var k = 0; k < interventionKinds.length; k++) {
			if (interventionKinds[k].kind === counts[i].kind) {
				index = k;
				break;
			}
		}
		byKind[index] += sessions;
	}
	return byKind;
}

function interpretationText(value) {
	return value === null ? "not available" : String(value);
}

function showAnalysisInterpretation(element, interpretation) {
	element.empty();
	element.append($("<div>").addClass("graph-header").attr({ role: "heading", "aria-level": "2" })
		.text("How the analyzed sessions were answered"));
	if (!interpretation || typeof interpretation !== "object") {
		element.append($("<p>").text(
			"How these sessions were answered, and which have a captured elapsed time, isn't available for this report."));
		return;
	}

	var samples = interpretation.durationSamples && typeof interpretation.durationSamples === "object" ?
		interpretation.durationSamples : {};
	element.append($("<p>").text(
		"Sessions analyzed: " + interpretationText(interpretationCount(interpretation.selectedSessions)) +
		". Became service calls: " + interpretationText(interpretationCount(interpretation.convertedSessions)) +
		"; not converted: " + interpretationText(interpretationCount(interpretation.skippedConversionSessions)) + "."));
	var hops = interpretationCount(interpretation.managedObservationSessions);
	if (hops === null || hops > 0) {
		element.append($("<p>").text(
			"Managed replay hops: " + interpretationText(hops) +
			" (sends: " + interpretationText(interpretationCount(interpretation.distinctManagedSendIds)) + ")."));
	}
	element.append($("<p>").text(interpretation.interventionExclusion === "none" ?
		"Sessions that XMAT answered or ended are included, as all others are." :
		"Whether sessions that XMAT answered or ended were left out isn't recorded."));

	var columns = [
		interpretationByKind(interpretation.byIntervention),
		interpretationByKind(samples.measuredByIntervention),
		interpretationByKind(samples.missingOrInvalidByIntervention)
	];
	var table = $("<table>").addClass("interpretation-table");
	table.append($("<tr>").addClass("header-row").append(
		$("<th>").attr("scope", "col").text("What XMAT did in the server's place"),
		$("<th>").attr("scope", "col").addClass("count").text("Sessions"),
		$("<th>").attr("scope", "col").addClass("count").text("With a time"),
		$("<th>").attr("scope", "col").addClass("count").text("Without a valid time")));
	$.each(interventionKinds, function (index, intervention) {
		var shown = intervention.kind === "None" || intervention.kind === "Unknown";
		$.each(columns, function (column, byKind) {
			shown = shown || byKind === null || byKind[index] > 0;
		});
		if (!shown) {
			return;
		}
		var row = $("<tr>").append($("<th>").attr({ scope: "row", title: intervention.description }).text(intervention.name));
		$.each(columns, function (column, byKind) {
			row.append($("<td>").addClass("count").text(interpretationText(byKind === null ? null : byKind[index])));
		});
		table.append(row);
	});
	table.append($("<tr>").addClass("total-row").append(
		$("<th>").attr("scope", "row").text("All analyzed sessions"),
		$("<td>").addClass("count").text(interpretationText(interpretationCount(interpretation.selectedSessions))),
		$("<td>").addClass("count").text(interpretationText(interpretationCount(samples.measured))),
		$("<td>").addClass("count").text(interpretationText(interpretationCount(samples.missingOrInvalid)))));
	element.append(table);
	element.append($("<p>").addClass("note").text(
		"Times are captured elapsed time, from each request to its response as XMAT recorded them: they can include " +
		"local responses, configured delays and pauses, and aren't server latency."));
}

function StatsPage() {
	this.timelineGraphData = [];
	this.timelineGraphOptions = {
			lines: {
				show: true
			},
			zoom: {
				interactive: true
			},
			pan: {
				interactive: true
			},
			xaxis: {
				min: 0,
				tickDecimals: 0,
				tickFormatter: function(number, obj) {
					var seconds = number % 60;
					var minutes = Math.floor(number / 60);
					
					if(seconds < 10) {
						return (minutes + ":0" + seconds);
					}
					else {
						return (minutes + ":" + seconds);
					}
				}
				
			},
			yaxis: {
				min: 0,
				tickDecimals: 0,
				minTickSize: 1,
			},
			grid: {
				backgroundColor: "#3C3C3C",
				borderColor: "black",
				borderWidth: 1
			}
		};
		
	this.callCountGraphData = [];
	this.callCountGraphOptions = {
			series: {
				bars: {
						show: true,
						barWidth: .6,
						align: "center",
						horizontal: true,
					lineWidth: 1
				},
				
			},
			colors: ["#00BB00"],
			yaxis: {
				mode: "categories",
				tickLength: 0,
				
			},
			grid: {
				backgroundColor: "#3C3C3C",
				borderColor: "black",
				borderWidth: 1,
			}
		};
}

StatsPage.prototype = {
	build: function(stats, calls) {
		this.stats = stats;
		this.calls = calls;
		this.countTitle = $("<div>").addClass("graph-header").text(this.calls["CallsPerEndpointLabel"]);
		this.callCountgraph = $("<div>").css({ "width": "780px", "height": "300px", "margin": "auto"});
		this._buildCountsGraph(this.stats);
		
		
		this.statDetails = $("<table>").addClass("stats-table");
		var header = $("<tr>");
		var endpoint = $("<td>").text(this.calls["EndpointLabel"]).addClass("endpoint");
		var totalCalls = $("<td>").text(this.calls["CallCountLabel"]).addClass("center-text");
		var avgTime = $("<td>").text(this.calls["AverageTimeLabel"]);
		this.statDetails.append(header.append(endpoint, totalCalls, avgTime));
		var details = this.statDetails;
		$.each(this.stats, function(index, stat) {
			var endpointRow = $("<tr>");
			var endpointName = endpointText(stat, API);
			var endpoint = $("<td>").addClass("endpoint").append(
				$("<b>").text(endpointName));
			var totalCalls = $("<td>").addClass("center-text").text(stat["Call Count"]);
			var avgTime = $("<td>").text(Number(stat["Average Time Between Calls"] / 1000).toFixed(3) + calls["SecondsLabel"]);

			endpointRow.append(endpoint, totalCalls, avgTime);
			details.append(endpointRow);
		});	
		
		this._setCountGraphData(API);
		
		this.timelineTitle = $("<div>").addClass("graph-header").text(this.calls["CallsPerSecondLabel"]);
		this.timelineGraph = $("<div>").css({ "width": "780px", "height": "300px", "margin": "auto"});
		var timelineGraphData = this.timelineGraphData;
		var startTime = calls["Start Time"];
		var endTimeRel = Number((calls["End Time"] - startTime) / 1000).toFixed(0);
		var maxHeight = 0;
		
		$.each(this.calls["Call List"], function(index, endpoint) {
			var endpointData = {
				id: endpointId(endpoint),
				label: escapeHtml(endpointText(endpoint, API)),
				data: [],
				endpoint: endpoint
			};
			var callsPerSecond = {};
			$.each(endpoint.Calls, function(index, call) {
				var relTime = ((call.ReqTime - startTime) / 1000).toFixed(0);
				if(callsPerSecond[relTime.toString()] === undefined)
				{
					callsPerSecond[relTime.toString()] = 0;
				}
				callsPerSecond[relTime.toString()]++;
			});
			
			if(callsPerSecond["0"] === undefined)
			{
				endpointData.data.push([0,0]);
			}
			
			for(second in callsPerSecond)
			{
				var secondNum = Number(second);
				
				if(callsPerSecond[(secondNum - 1).toString()] === undefined)
				{
					endpointData.data.push([ secondNum - 1, 0 ]);
				}
				
				endpointData.data.push([ secondNum, callsPerSecond[second] ]);
				
				if(callsPerSecond[second] > maxHeight) {
					maxHeight = callsPerSecond[second];
				}
				
				if(callsPerSecond[(secondNum + 1).toString()] === undefined)
				{
					endpointData.data.push([ secondNum + 1, 0 ]);
				}
			}
			
			timelineGraphData.push(endpointData)
		});
		
		this.timelineGraphOptions.xaxis.zoomRange = [5,endTimeRel];
		this.timelineGraphOptions.xaxis.panRange = [0,endTimeRel];
		this.timelineGraphOptions.xaxis.max = endTimeRel;
		
		this.timelineGraphOptions.yaxis.zoomRange = [5,maxHeight * 1.1];
		this.timelineGraphOptions.yaxis.panRange = [0,maxHeight * 1.1];
		this.timelineGraphOptions.yaxis.max = maxHeight * 1.1;

	},
	show: function(element) {
		element.append(this.countTitle, this.callCountgraph, this.timelineTitle, this.timelineGraph, this.statDetails);
	},
	changeAPI: function (API) {
		this._setCountGraphData(API);
		this._buildCountsGraph();
		
		this.statDetails.empty();
		var header = $("<tr>").addClass("header-row");
		var endpoint = $("<td>").text(this.calls["EndpointLabel"]).addClass("endpoint");
		var totalCalls = $("<td>").text(this.calls["CallCountLabel"]).addClass("center-text");
		var avgTime = $("<td>").text(this.calls["AverageTimeLabel"]).addClass("center-text");
		this.statDetails.append(header.append(endpoint, totalCalls, avgTime));
		var details = this.statDetails;
		$.each(this.stats, function (index, stat) {
			var endpointRow = $("<tr>");
			var endpointName = endpointText(stat, API);
			var endpoint = $("<td>").addClass("endpoint").text(endpointName);
			var totalCalls = $("<td>").addClass("center-text").text(stat["Call Count"]);
			var avgTime = $("<td>").addClass("time").text(Number(stat["Average Time Between Calls"] / 1000).toFixed(3) + calls["SecondsLabel"]);

			endpointRow.append(endpoint, totalCalls, avgTime);
			details.append(endpointRow);
		});
		
		$.each(this.timelineGraphData, function(index, endpoint) {
			endpoint.label = escapeHtml(endpointText(endpoint.endpoint, API));
		});
		
		this._buildCountsGraph();
		this._buildTimelineGraph();
	},
	// Count-graph categories are endpoint identities; their ticks show the display text.
	_setCountGraphData: function(api) {
		var data = [];
		var labels = {};
		$.each(this.stats, function(index, stat) {
			data.push([ stat["Call Count"], endpointId(stat) ]);
			labels[endpointId(stat)] = escapeHtml(endpointText(stat, api));
		});
		this.callCountGraphData = data;
		this.callCountGraphOptions.yaxis.ticks = function(axis) {
			var ticks = [];
			for (var id in axis.categories) {
				var position = axis.categories[id];
				if (position >= axis.min && position <= axis.max) {
					ticks.push([ position, labels[id] ]);
				}
			}
			ticks.sort(function(a, b) { return a[0] - b[0]; });
			return ticks;
		};
	},
	_buildCountsGraph: function() {
		this.callCountgraph.empty();
		$.plot(this.callCountgraph, [ this.callCountGraphData ], xmatChartOptions(this.callCountGraphOptions, "bars"));
	},
	_buildTimelineGraph: function() {
		this.timelineGraph.empty();
		$.plot(this.timelineGraph, this.timelineGraphData, xmatChartOptions(this.timelineGraphOptions, "lines"));
	}
}

var getRule = function(ruleName, rules){
	for(var i = 0; i < rules.length; ++i){
		if(rules[i].Name === ruleName)
		{
			return rules[i];
		}
	} 
	return null;
}

var getUrlParameter = function getUrlParameter(sParam) {
	var sPageURL = decodeURIComponent(window.location.search.substring(1)),
		sURLVariables = sPageURL.split('&'),
		sParameterName,
		i;

	for (i = 0; i < sURLVariables.length; i++) {
		sParameterName = sURLVariables[i].split('=');

		if (sParameterName[0] === sParam) {
			return sParameterName[1] === undefined ? true : sParameterName[1];
		}
	}
};

function toggleExpanderElemement(obj) {
	if (obj.data[0].expanded === true) {
		obj.data[0].expandElement.hide();
		obj.data[0].expanded = false;

		obj.data[1].removeClass("atg-expander-expanded");

		if (obj.data[2] != undefined) {
			obj.data[2].removeClass("expanded");
		}
	}
	else {
		obj.data[0].expandElement.show();
		obj.data[0].expanded = true;

		obj.data[1].addClass("atg-expander-expanded");

		if (obj.data[2] != undefined) {
			obj.data[2].addClass("expanded");
		}
	}
};

$.fn.fixThis = function () {
	return this.each(function (index) {
		var $this = $(this), $t_fixed;
		function init() {
			$this.wrap('<div />');
			$t_fixed = $this.clone();
			$t_fixed.removeAttr("id");
			$t_fixed.addClass("endpoint-header-fixed").insertBefore($this).width($this.width());
			var containerPosition = $(".result-container").offset().top;
			$t_fixed.css("top", containerPosition + "px");
			$t_fixed.hide();
		}
		function scrollFixed() {
			var offset = $(this).offset().top,
			tableOffsetTop = $this.parent().parent().offset().top,
			tableOffsetBottom = tableOffsetTop + $this.parent().parent().parent().height();

			if ($t_fixed.is(":hidden") == false && (offset < tableOffsetTop || offset > tableOffsetBottom)) {
				$t_fixed.hide();
			}
			else if (offset >= tableOffsetTop && offset <= tableOffsetBottom && $t_fixed.is(":hidden")) {
				$t_fixed.show();
			}
		}
		function scrollFixedWindow() {
			var offset = $(".result-container").offset().top;
			$t_fixed.css("top", offset - $(window).scrollTop());
		}
		var container = $(".result-container");
		container.scroll(scrollFixed);
		$(window).scroll(scrollFixedWindow);
		init();
	});
};















