import axios from 'axios';
import { titleCase } from 'title-case';

if (process.env.GITHUB_TOKEN) axios.defaults.headers.common['Authorization'] = `token ${process.env.GITHUB_TOKEN}`;
else throw new Error('GITHUB_TOKEN is required to update the pull request title.');


const url = `https://api.github.com/repos/${process.env.GITHUB_REPOSITORY}/pulls/${process.env.PR_NUMBER}`;
const { data: pr } = await axios.get(url);
const title = titleCase(pr.title);
if (pr.state === 'open' && pr.head.sha === process.env.PR_SHA && title !== pr.title)
    await axios.patch(url, { title });
