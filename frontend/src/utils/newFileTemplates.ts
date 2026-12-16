export interface NewFileTemplate {
  id: 'txt' | 'md' | 'docx' | 'xlsx' | 'pptx' | 'json' | 'csv' | 'html' | 'yaml' | 'py';
  label: string;
  baseName: string;
  extension: string;
  group: 'document' | 'code';
}

export const NEW_FILE_TEMPLATES: NewFileTemplate[] = [
  { id: 'txt', label: '文本文档', baseName: '新建文件', extension: '.txt', group: 'document' },
  { id: 'md', label: 'Markdown 文档', baseName: '新建文档', extension: '.md', group: 'document' },
  { id: 'docx', label: 'Word 文档', baseName: '新建 Word 文档', extension: '.docx', group: 'document' },
  { id: 'xlsx', label: 'Excel 表格', baseName: '新建 Excel 表格', extension: '.xlsx', group: 'document' },
  { id: 'pptx', label: 'PowerPoint 演示文稿', baseName: '新建演示文稿', extension: '.pptx', group: 'document' },
  { id: 'json', label: 'JSON 文件', baseName: '新建数据', extension: '.json', group: 'code' },
  { id: 'csv', label: 'CSV 表格', baseName: '新建表格', extension: '.csv', group: 'code' },
  { id: 'html', label: 'HTML 网页', baseName: '新建网页', extension: '.html', group: 'code' },
  { id: 'yaml', label: 'YAML 配置', baseName: '新建配置', extension: '.yaml', group: 'code' },
  { id: 'py', label: 'Python 脚本', baseName: '新建脚本', extension: '.py', group: 'code' },
];
