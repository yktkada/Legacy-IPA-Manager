import './ui/styles.css';
import { CyDownloadApp } from './ui/app.ts';

const root = document.getElementById('app');
if (root) {
  new CyDownloadApp(root).mount();
}
