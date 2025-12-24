FROM node:18-alpine

WORKDIR /app

# Копируем файлы
COPY package.json  ./
COPY index.html ./

# Устанавливаем зависимости
RUN npm install

# Запускаем простой HTTP сервер
CMD ["npx", "http-server", ".", "-p", "3000", "-c-1"]
