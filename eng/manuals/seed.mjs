// The sample app and its invented data for the screenshots of the manuals (docs/manuals).
//
// Usage (after `eng/manuals/server.sh up` and building eng/manuals/app.yaml, see eng/manuals/README.md):
//     node eng/manuals/seed.mjs <SampleServiceDesk.zip>
//
// 1. Imports the sample solution (Service Desk) and publishes it.
// 2. Adds a timeline to the main forms of Customer and Service request: an app definition cannot place a timeline yet, so
//    the script adds one to the FormXml of the imported forms (a fixture of the screenshots, not a pattern for apps).
// 3. Creates two users with the Service Agent role, invented customers, service requests, visits, notes, tasks and phone
//    calls, and a dashboard with a chart.
// Every name, address, number and email address is invented. Safe to run again: rows are matched by name.
// Writes the ids the screenshot script needs to <server dir>/manuals-seed.json.
import { readFileSync, writeFileSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { ADMIN, SEED_FILE, api } from './lib.mjs';

const zipPath = process.argv[2];
if (!zipPath) { console.error('usage: node eng/manuals/seed.mjs <SampleServiceDesk.zip>'); process.exit(2); }

const STATUS = { New: 130000000, 'In progress': 130000001, 'Waiting on customer': 130000002, Resolved: 130000003 };
const PRIORITY = { Low: 130000010, Normal: 130000011, High: 130000012, Urgent: 130000013 };
const SEGMENT = { 'Small business': 130000020, 'Mid-market': 130000021, Enterprise: 130000022 };
const TIMELINE = '{06375649-C143-495E-A496-C962E5B4488E}';
const day = (n, hour = 9) => { const d = new Date(); d.setUTCDate(d.getUTCDate() + n); d.setUTCHours(hour, 0, 0, 0); return d.toISOString(); };
const q = (s) => s.replace(/'/g, "''");

async function first(set, filter, select) {
  const r = await api('GET', `${set}?$select=${select}&$filter=${encodeURIComponent(filter)}&$top=1`);
  return r.value[0];
}
async function upsertByName(set, idCol, nameCol, name, body) {
  const row = await first(set, `${nameCol} eq '${q(name)}'`, idCol);
  if (row) { await api('PATCH', `${set}(${row[idCol]})`, body); return row[idCol]; }
  return api('POST', set, { [nameCol]: name, ...body });
}

// 1. The solution.
await api('POST', 'ImportSolution', {
  CustomizationFile: readFileSync(zipPath).toString('base64'), OverwriteUnmanagedCustomizations: true,
  PublishWorkflows: true, ImportJobId: randomUUID(),
});
const appId = (await first('appmodules', "uniquename eq 'smp_ServiceDesk'", 'appmoduleid')).appmoduleid;

// 2. A timeline beside the first tab of the two main forms.
for (const table of ['smp_customer', 'smp_request']) {
  const form = await first('systemforms', `objecttypecode eq '${table}' and type eq 2`, 'systemformid,formxml');
  if (form.formxml.includes(TIMELINE)) continue;
  const at = form.formxml.indexOf('<column width="100%">');
  const end = form.formxml.indexOf('</column>', at) + '</column>'.length;
  const timeline = `<column width="40%"><sections><section id="{${randomUUID()}}" showlabel="false" showbar="false" columns="1">` +
    '<labels><label description="Timeline" languagecode="1033" /></labels><rows><row>' +
    `<cell id="{${randomUUID()}}" showlabel="false" rowspan="20"><labels><label description="Timeline" languagecode="1033" /></labels>` +
    `<control id="notescontrol" classid="${TIMELINE}" /></cell></row></rows></section></sections></column>`;
  const formxml = form.formxml.slice(0, at) + '<column width="60%">' +
    form.formxml.slice(at + '<column width="100%">'.length, end) + timeline + form.formxml.slice(end);
  await api('PATCH', `systemforms(${form.systemformid})`, { formxml });
}
await api('POST', 'PublishAllXml', {});

// 3. Users.
const bu = (await api('GET', 'WhoAmI')).BusinessUnitId;
const roleId = (await first('roles', "name eq 'Service Agent'", 'roleid')).roleid;
const basicId = (await first('roles', "name eq 'Basic User'", 'roleid'))?.roleid;
const USERS = {
  'Alex Morgan': { oid: '6c1f0a10-0000-4000-8000-000000000001', email: 'alex.morgan@example.com' },
  'Jordan Lee': { oid: '6c1f0a10-0000-4000-8000-000000000002', email: 'jordan.lee@example.com' },
};
const users = {};
for (const [name, u] of Object.entries(USERS)) {
  let row = await first('systemusers', `azureactivedirectoryobjectid eq ${u.oid}`, 'systemuserid');
  const id = row?.systemuserid ?? await api('POST', 'systemusers', {
    fullname: name, internalemailaddress: u.email, azureactivedirectoryobjectid: u.oid,
    'businessunitid@odata.bind': `/businessunits(${bu})`,
  });
  for (const r of [roleId, basicId].filter(Boolean)) {
    await api('POST', `systemusers(${id})/systemuserroles_association/$ref`,
      { '@odata.id': `${process.env.MANUALS_URL || 'http://localhost:5000'}/api/data/v9.2/roles(${r})` }).catch(() => {});
  }
  users[name] = { id, oid: u.oid, name };
}
const owner = (name) => ({ 'ownerid@odata.bind': `/systemusers(${users[name].id})` });

// 4. Customers, requests, visits.
const CUSTOMERS = [
  ['Brightwater Supplies', 'Lisbon', 'Mid-market', '+351 21 000 0142', 'service@brightwater.example', true],
  ['Northfield Bakery', 'Turin', 'Small business', '+39 011 000 0188', 'info@northfield.example', false],
  ['Larkspur Clinics', 'Lyon', 'Enterprise', '+33 4 00 00 01 77', 'facilities@larkspur.example', true],
  ['Copperleaf Hotels', 'Vienna', 'Enterprise', '+43 1 000 0193', 'maintenance@copperleaf.example', true],
  ['Tidewell Logistics', 'Rotterdam', 'Mid-market', '+31 10 000 0129', 'ops@tidewell.example', true],
  ['Quillon Print Studio', 'Ghent', 'Small business', '+32 9 000 0156', 'hello@quillon.example', false],
];
const customers = {};
for (const [name, city, segment, phone, email, contract] of CUSTOMERS) {
  customers[name] = await upsertByName('smp_customers', 'smp_customerid', 'smp_name', name, {
    smp_city: city, smp_segment: SEGMENT[segment], smp_phone: phone, smp_email: email, smp_contract: contract,
    ...owner('Alex Morgan'),
  });
}
const REQUESTS = [
  ['Cold room temperature alarm', 'Brightwater Supplies', 'In progress', 'Urgent', 1, 1800],
  ['Replace loading dock door sensor', 'Brightwater Supplies', 'New', 'Normal', 6, 420],
  ['Annual check of the ovens', 'Northfield Bakery', 'New', 'Low', 12, 650],
  ['Air handling unit noise', 'Larkspur Clinics', 'Waiting on customer', 'High', 3, 2400],
  ['Lift inspection certificate', 'Copperleaf Hotels', 'In progress', 'High', 2, 900],
  ['Boiler pressure drops at night', 'Copperleaf Hotels', 'New', 'Urgent', 1, 1500],
  ['Warehouse lighting upgrade quote', 'Tidewell Logistics', 'Waiting on customer', 'Normal', 9, 5200],
  ['Forklift charger fault', 'Tidewell Logistics', 'In progress', 'Normal', 4, 760],
  ['Printer room ventilation', 'Quillon Print Studio', 'New', 'Low', 15, 380],
  ['Water leak under reception', 'Larkspur Clinics', 'Resolved', 'High', -2, 300],
];
const requests = {};
for (const [title, customer, status, priority, due, estimate] of REQUESTS) {
  requests[title] = await upsertByName('smp_requests', 'smp_requestid', 'smp_name', title, {
    'smp_customerid@odata.bind': `/smp_customers(${customers[customer]})`, smp_status: STATUS[status],
    smp_priority: PRIORITY[priority], smp_duedate: day(due), smp_estimate: estimate,
    smp_description: `${title} at ${customer}. Invented sample data for the manuals.`,
    ...owner(['Copperleaf Hotels', 'Larkspur Clinics'].includes(customer) ? 'Jordan Lee' : 'Alex Morgan'),
  });
}
const VISITS = [
  ['First inspection', 'Cold room temperature alarm', -1, 'Alex Morgan'],
  ['Compressor replacement', 'Cold room temperature alarm', 2, 'Jordan Lee'],
  ['Final test', 'Cold room temperature alarm', 5, 'Alex Morgan'],
  ['Lift inspection', 'Lift inspection certificate', 2, 'Jordan Lee'],
];
for (const [name, request, when, tech] of VISITS) {
  const full = `${name} - ${request}`;
  await upsertByName('smp_visits', 'smp_visitid', 'smp_name', full, {
    'smp_requestid@odata.bind': `/smp_requests(${requests[request]})`, smp_visitdate: day(when, 8),
    'smp_technicianid@odata.bind': `/systemusers(${users[tech].id})`, ...owner(tech),
  });
}

// 5. Activities and notes of Brightwater Supplies and of its urgent request.
async function activity(set, subject, body) {
  const row = await first(set, `subject eq '${q(subject)}'`, 'activityid');
  return row?.activityid ?? api('POST', set, { subject, ...body });
}
const bw = customers['Brightwater Supplies'], cold = requests['Cold room temperature alarm'];
// Share the cold-room request with Jordan Lee, so the Share pane has a row to show.
await api('POST', 'GrantAccess', {
  Target: { '@odata.type': 'Microsoft.Dynamics.CRM.smp_request', smp_requestid: cold },
  PrincipalAccess: {
    Principal: { '@odata.type': 'Microsoft.Dynamics.CRM.systemuser', systemuserid: users['Jordan Lee'].id },
    AccessMask: 'ReadAccess, WriteAccess, AppendToAccess',
  },
});
await activity('tasks', 'Send the compressor quote', { description: 'Quote for the new compressor, with installation.',
  scheduledend: day(1), 'regardingobjectid_smp_request_task@odata.bind': `/smp_requests(${cold})`, ...owner('Alex Morgan') });
await activity('tasks', 'Confirm access hours with the warehouse', { scheduledend: day(-1),
  'regardingobjectid_smp_customer_task@odata.bind': `/smp_customers(${bw})`, ...owner('Alex Morgan') });
await activity('phonecalls', 'Call about the cold room alarm', { description: 'The alarm went off twice last night.',
  scheduledend: day(0), 'regardingobjectid_smp_customer_phonecall@odata.bind': `/smp_customers(${bw})`, ...owner('Alex Morgan') });
for (const [subject, text, table, id] of [
  ['Site access', 'Badge at the north gate; ask for the warehouse manager.', 'smp_customer', bw],
  ['Alarm log', 'Temperature reached 9 °C between 02:10 and 02:40.', 'smp_request', cold],
]) {
  const row = await first('annotations', `subject eq '${q(subject)}'`, 'annotationid');
  // Written as Alex Morgan, who owns them: Basic User reads the notes a user owns.
  if (!row) await api('POST', 'annotations', { subject, notetext: text, [`objectid_${table}@odata.bind`]: `/${table}s(${id})` }, users['Alex Morgan']);
}

// 6. A dashboard with a chart of the open requests by status, and the open requests' list.
const viewId = (await first('savedqueries', "name eq 'Open service requests'", 'savedqueryid')).savedqueryid;
const chartName = 'Open requests by status';
const chart = await first('savedqueryvisualizations', `name eq '${chartName}'`, 'savedqueryvisualizationid');
const chartId = chart?.savedqueryvisualizationid ?? await api('POST', 'savedqueryvisualizations', {
  name: chartName, primaryentitytypecode: 'smp_request',
  datadescription: '<datadefinition><fetchcollection><fetch mapping="logical" aggregate="true"><entity name="smp_request">' +
    '<attribute alias="count" name="smp_requestid" aggregate="count" /><attribute groupby="true" alias="status" name="smp_status" />' +
    '</entity></fetch></fetchcollection><categorycollection><category><measurecollection><measure alias="count" /></measurecollection>' +
    '</category></categorycollection></datadefinition>',
  presentationdescription: '<Chart><Series><Series ChartType="Column" IsValueShownAsLabel="True" /></Series>' +
    '<ChartAreas><ChartArea /></ChartAreas><Titles><Title Text="Open requests by status" /></Titles></Chart>',
});
const dashName = 'Service overview';
let dash = await first('systemforms', `name eq '${dashName}' and type eq 0`, 'systemformid');
if (!dash) {
  const cell = (label, inner) => `<cell id="{${randomUUID()}}" showlabel="true" rowspan="12" colspan="1"><labels><label description="${label}" languagecode="1033" /></labels>${inner}</cell>`;
  const sub = (id, mode) => `<control id="${id}" classid="{E7A81278-8635-4d9e-8D4D-59480B391C5B}" indicationOfSubgrid="true"><parameters>` +
    `<TargetEntityType>smp_request</TargetEntityType><ViewId>{${viewId}}</ViewId><RecordsPerPage>8</RecordsPerPage>` +
    `<ChartGridMode>${mode}</ChartGridMode>${mode === 'Chart' ? `<VisualizationId>{${chartId}}</VisualizationId>` : ''}<EnableViewPicker>false</EnableViewPicker>` +
    '<EnableChartPicker>false</EnableChartPicker></parameters></control>';
  const section = (label, c) => `<section id="{${randomUUID()}}" showlabel="false" showbar="false" columns="1"><labels><label description="${label}" languagecode="1033" /></labels><rows><row>${c}</row></rows></section>`;
  const formxml = `<form><tabs><tab id="{${randomUUID()}}" verticallayout="true"><labels><label description="Dashboard" languagecode="1033" /></labels><columns>` +
    `<column width="45%"><sections>${section('Chart', cell(chartName, sub('chart', 'Chart')))}</sections></column>` +
    `<column width="55%"><sections>${section('List', cell('Open service requests', sub('list', 'Grid')))}</sections></column>` +
    '</columns></tab></tabs></form>';
  dash = { systemformid: await api('POST', 'systemforms', { name: dashName, type: 0, objecttypecode: 'none', formxml }) };
}
await api('POST', 'PublishAllXml', {});

writeFileSync(SEED_FILE, JSON.stringify({ appId, users, customers, requests, dashboardId: dash.systemformid, admin: ADMIN }, null, 2));
console.log(`seeded: app ${appId}, ${Object.keys(customers).length} customers, ${Object.keys(requests).length} requests`);
